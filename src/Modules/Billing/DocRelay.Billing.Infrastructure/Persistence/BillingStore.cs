using DocRelay.Billing.Application.Subscriptions;
using DocRelay.Billing.Application.Trials;
using DocRelay.Billing.Domain.Subscriptions;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>
/// Billing-owned persistence of trial provisioning and the billing reads (B01 design §5.3, §5.8), through
/// <see cref="BillingDbContext"/>: provisioning joins the delivery's tenant unit of work; the reads run in the request's tenant
/// transaction of the authorized workspace. It touches <c>billing.*</c> only (AR-1). The database time comes from
/// <see cref="BillingClock"/> (RS-53). Every write is an EF insert of a column set the runtime role is granted;
/// no row is updated or deleted here.
/// </summary>
internal sealed class BillingStore(BillingDbContext db, ITenantUnitOfWork unitOfWork, IWorkspaceScope scope)
    : ITrialProvisioningStore, IBillingReadStore
{
    /// <summary>Provisioning runs only inside the delivery's tenant unit of work (fail closed).</summary>
    private Guid WorkspaceId =>
        unitOfWork.IsActive && scope.WorkspaceId is { } id
            ? id
            : throw new InvalidOperationException("Trial provisioning runs only inside the caller's tenant unit of work.");

    /// <summary>The reads run in the request's tenant transaction for the entered (authorized) workspace.</summary>
    private Guid ReadScope =>
        scope.WorkspaceId ?? throw new InvalidOperationException("Billing reads need an entered workspace scope.");

    public async Task<bool> AnySubscriptionAsync(CancellationToken cancellationToken)
    {
        _ = WorkspaceId;
        return await db.ExecuteInTenantTransactionAsync(ct => db.Subscriptions.AsNoTracking().AnyAsync(ct), cancellationToken).ConfigureAwait(false);
    }

    public async Task<TrialPrice?> FindTrialPriceAsync(string region, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _ = WorkspaceId;
        // Provisioning does not filter on plans.active or published_at (OD-B01-1 b; deliberate, design §5.3 step 4): the trial
        // references the real, unpublished seeded price, valid now. Listing eligibility is a separate rule (listEligiblePrices).
        var query =
            from price in db.Prices.AsNoTracking()
            join version in db.PlanVersions.AsNoTracking() on price.PlanVersionId equals version.Id
            join plan in db.Plans.AsNoTracking() on version.PlanId equals plan.Id
            where plan.Code == TrialTerms.PlanCode && version.Revision == TrialTerms.PlanRevision
                  && price.Region == region && price.IntervalCode == TrialTerms.Interval
                  && price.ValidFrom <= now && (price.ValidTo == null || price.ValidTo > now)
            orderby price.ValidFrom descending, price.Id
            select new TrialPrice(price.Id, version.Id, version.ActiveCollectionLimit, version.SeatLimit, version.StorageLimitBytes, version.Features);
        return await db.ExecuteInTenantTransactionAsync(ct => query.FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken)
    {
        _ = WorkspaceId;
        return await db.ExecuteInTenantTransactionAsync(ct => BillingClock.NowAsync(db, ct), cancellationToken).ConfigureAwait(false);
    }


    public async Task InsertTrialAsync(TrialPrice price, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(price);
        var workspaceId = WorkspaceId;
        var start = now.ToUniversalTime();
        var subscriptionId = Guid.CreateVersion7(start);
        var seats = Account(workspaceId, "seats", committed: 1, start);

        // The tenant foreign keys are reviewed SQL, unknown to EF, so the rows are saved in dependency order (parents first) in
        // the one transaction: the subscription and the accounts, then the entitlement and the ledger row.
        db.Subscriptions.Add(new SubscriptionRow
        {
            Id = subscriptionId,
            WorkspaceId = workspaceId,
            PriceId = price.PriceId,
            Status = EffectiveAccess.Trialing,
            Provider = TrialTerms.Provider,
            PeriodStart = start,
            PeriodEnd = start + TrialTerms.Length,
            TrialEnd = start + TrialTerms.Length,
            CancelAtPeriodEnd = false,
            Version = 1,
            CreatedAt = start,
        });
        db.UsageAccounts.AddRange(seats, Account(workspaceId, "active_collections", committed: 0, start), Account(workspaceId, "storage_bytes", committed: 0, start));
        await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            db.Entitlements.Add(new EntitlementRow
            {
                Id = Guid.CreateVersion7(start),
                WorkspaceId = workspaceId,
                SubscriptionId = subscriptionId,
                PlanVersionId = price.PlanVersionId,
                ActiveCollectionLimit = price.ActiveCollectionLimit,
                SeatLimit = price.SeatLimit,
                StorageLimitBytes = price.StorageLimitBytes,
                Features = price.Features,
                Version = 1,
                CreatedAt = start,
            });
            db.UsageLedger.Add(new UsageLedgerRow
            {
                Id = Guid.CreateVersion7(start),
                WorkspaceId = workspaceId,
                UsageAccountId = seats.Id,
                OperationKey = TrialTerms.OwnerSeatOperationKey,
                CommittedDelta = 1,
                ReservedDelta = 0,
                ReasonCode = TrialTerms.ProvisioningReason,
                CreatedAt = start,
            });
            return await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SubscriptionSnapshot?> ReadSubscriptionAsync(CancellationToken cancellationToken)
    {
        _ = ReadScope;
        var query =
            from subscription in db.Subscriptions.AsNoTracking()
            join price in db.Prices.AsNoTracking() on subscription.PriceId equals price.Id
            where subscription.EndedAt == null
            select new
            {
                subscription.Id, subscription.Status, subscription.PriceId, price.Region, subscription.PeriodEnd, subscription.TrialEnd,
                subscription.EndedAt, subscription.CancelAtPeriodEnd, subscription.GraceUntil, subscription.Version,
            };
        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var row = await query.SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            var now = await BillingClock.NowAsync(db, ct).ConfigureAwait(false);
            return new SubscriptionSnapshot(row.Id, row.Status, row.PriceId, row.Region, row.PeriodEnd, row.TrialEnd, row.EndedAt,
                row.CancelAtPeriodEnd, row.GraceUntil, row.Version, now);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PriceDetails>> ListEligiblePricesAsync(string region, KeysetPosition? after, int take, CancellationToken cancellationToken)
    {
        _ = ReadScope;
        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var now = await BillingClock.NowAsync(db, ct).ConfigureAwait(false);
            var query =
                from price in db.Prices.AsNoTracking()
                join version in db.PlanVersions.AsNoTracking() on price.PlanVersionId equals version.Id
                join plan in db.Plans.AsNoTracking() on version.PlanId equals plan.Id
                where plan.Active && version.PublishedAt != null && version.PublishedAt <= now && price.Region == region
                      && price.ValidFrom <= now && (price.ValidTo == null || price.ValidTo > now)
                select new { price, version, plan };
            if (after is { } position)
            {
                var (amount, id) = (PricePosition.AmountOf(position), position.Id);
                query = query.Where(r => r.price.AmountMinor > amount || (r.price.AmountMinor == amount && r.price.Id.CompareTo(id) > 0));
            }

            var rows = await query.OrderBy(static r => r.price.AmountMinor).ThenBy(static r => r.price.Id).Take(take)
                .Select(static r => new PriceDetails(r.price.Id, r.version.Id, r.plan.Name, r.price.Region, r.price.Currency, r.price.IntervalCode,
                    r.price.AmountMinor, r.version.ActiveCollectionLimit, r.version.SeatLimit, r.version.StorageLimitBytes))
                .ToListAsync(ct).ConfigureAwait(false);
            return (IReadOnlyList<PriceDetails>)rows;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UsageDetails> ReadUsageAsync(CancellationToken cancellationToken)
    {
        _ = ReadScope;
        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var rows = await (
                    from e in db.Entitlements.AsNoTracking()
                    from a in db.UsageAccounts.AsNoTracking()
                    select new { a.Dimension, a.Committed, a.Reserved, e.SeatLimit, e.ActiveCollectionLimit, e.StorageLimitBytes })
                .ToListAsync(ct).ConfigureAwait(false);
            var now = await BillingClock.NowAsync(db, ct).ConfigureAwait(false); // after the read: asOf is never older than the data
            var items = new List<UsageItemDetails>(3);
            foreach (var dimension in UsageOrder)
            {
                if (rows.SingleOrDefault(r => r.Dimension == dimension) is { } r)
                {
                    long limit = dimension switch { "seats" => r.SeatLimit, "active_collections" => r.ActiveCollectionLimit, _ => r.StorageLimitBytes };
                    items.Add(new UsageItemDetails(dimension, limit, r.Committed, r.Reserved));
                }
            }

            return new UsageDetails(items, now);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The dimension order of getUsage and of the quota lock order (design §5.7): an explicit list, never enum values.</summary>
    internal static readonly string[] UsageOrder = ["seats", "active_collections", "storage_bytes"];

    private static UsageAccountRow Account(Guid workspaceId, string dimension, long committed, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        WorkspaceId = workspaceId,
        Dimension = dimension,
        Committed = committed,
        Reserved = 0,
        Version = 1,
        CreatedAt = now,
    };
}
