using System.Buffers;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Billing.Infrastructure.Quotas;

/// <summary>
/// The quota reservation port (B01 design §5.6, §5.7; criteria 3 and 4; invariants I-B4..I-B6, I-B10), through
/// <see cref="BillingDbContext"/> joined to the caller's tenant unit of work. Raw SQL (inventory): RS-54 the account row lock
/// (<c>FOR NO KEY UPDATE</c>), RS-55 the reservation row lock (<c>FOR NO KEY UPDATE</c>), RS-53 the database time after the
/// locks. Counters change only by <b>relative</b> set-based updates, so an earlier unlocked read in the same context can never
/// cause a lost update (QR-14); status changes are conditional on the expected status. Every counter change writes exactly
/// one ledger row with a port-generated, prefixed key (<c>r:</c>, <c>c:</c>, <c>x:</c>; provisioning uses <c>p:</c>), so no
/// caller key collides with another. Lock order (one total order): the account of the dimension, then that dimension's
/// reservation; the entitlement is read, never locked (LK-2). Within one transaction, dimensions are taken in the order of
/// <see cref="LockOrder"/> (seats, active collections, storage; design §5.7): a call that would lock an earlier dimension
/// after a later one is refused before it locks anything (LK-4), so no two commands can wait on each other's accounts
/// (LK-1). It answers from Billing data only (ADR-019 §2.5.6).
/// </summary>
public sealed class UsageReservations(BillingDbContext db, ITenantUnitOfWork unitOfWork, IWorkspaceScope scope) : IUsageReservations
{
    public const int MaxOperationKeyLength = 176;
    public const long MaxQuantity = 1_000_000_000_000_000L;

    private const string Reserved = "reserved";
    private const string Committed = "committed";
    private const string Released = "released";

    /// <summary>The one dimension order of quota locks (design §5.7): an explicit list, never the enum's integer values.</summary>
    private static readonly string[] LockOrder = ["seats", "active_collections", "storage_bytes"];

    // The latest dimension this port locked, and the transaction it locked it in (a scope may run several transactions).
    private (Guid Transaction, int Rank)? _lockedUpTo;

    // No regular expression: its generated helper reads AppContext data, which a port implementation must not (ADR-019 §2.5.3 (4)).
    private static readonly SearchValues<char> OperationKeyCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789:._-");

    public static string Wire(QuotaDimension dimension) => dimension switch
    {
        QuotaDimension.Seats => "seats",
        QuotaDimension.ActiveCollections => "active_collections",
        QuotaDimension.StorageBytes => "storage_bytes",
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), "Unknown quota dimension."),
    };

    public static string Wire(UsageAdmission admission) => admission switch
    {
        UsageAdmission.NewStart => "new_start",
        UsageAdmission.ExistingDelivery => "existing_delivery",
        _ => throw new ArgumentOutOfRangeException(nameof(admission), "Unknown admission kind."),
    };

    public async Task<UsageReservationOutcome> ReserveAsync(UsageReservationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dimension = Wire(request.Dimension);
        var admission = Wire(request.Admission);
        ValidateKey(request.OperationKey);
        if (request.Quantity is < 1 or > MaxQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The quantity must be between 1 and 10^15.");
        }

        if (request.Dimension is QuotaDimension.Seats or QuotaDimension.ActiveCollections && request.Quantity != 1)
        {
            throw new ArgumentException("Seats and active collections are reserved one at a time.", nameof(request));
        }

        if (request.Admission == UsageAdmission.ExistingDelivery && request.Dimension != QuotaDimension.StorageBytes)
        {
            throw new ArgumentException("The existing-delivery allowance applies to storage only.", nameof(request));
        }

        var workspaceId = Enter(cancellationToken);
        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            // 1. Lock the account (in the dimension order); no account or no entitlement means the workspace is not provisioned.
            EnterDimension(dimension);
            var account = await LockAccountAsync(workspaceId, dimension, ct).ConfigureAwait(false);
            var entitlement = account is null
                ? null
                : await db.Entitlements.AsNoTracking()
                    .Select(static e => new { e.ActiveCollectionLimit, e.SeatLimit, e.StorageLimitBytes, e.Features })
                    .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (account is null || entitlement is null)
            {
                return new UsageReservationOutcome(ReservationResult.NotProvisioned, null);
            }

            // 2. The key, read under the account lock: the exact same reservation, still in effect, is AlreadyApplied.
            var existing = await db.UsageReservations.AsNoTracking()
                .Where(r => r.IdempotencyKey == request.OperationKey)
                .Select(static r => new { r.Id, r.UsageAccountId, r.Admission, r.ResourceId, r.Quantity, r.Status })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing.UsageAccountId == account.Id && existing.Admission == admission && existing.ResourceId == request.ResourceId
                       && existing.Quantity == request.Quantity && existing.Status is Reserved or Committed
                    ? new UsageReservationOutcome(ReservationResult.AlreadyApplied, existing.Id)
                    : throw new InvalidOperationException("An operation key is never reused for another reservation.");
            }

            // 3. The bound, overflow-safe on the locked counters.
            long limit = request.Dimension switch
            {
                QuotaDimension.Seats => entitlement.SeatLimit,
                QuotaDimension.ActiveCollections => entitlement.ActiveCollectionLimit,
                _ => entitlement.StorageLimitBytes,
            };
            var bound = (Int128)limit;
            if (request.Admission == UsageAdmission.ExistingDelivery)
            {
                bound += (Int128)limit * PlanFeatures.StorageOverageBasisPoints(entitlement.Features) / 10_000;
            }

            if ((Int128)request.Quantity > bound - account.Committed - account.Reserved)
            {
                return new UsageReservationOutcome(ReservationResult.Exceeded, null);
            }

            // 4. A relative counter update, the reservation, then its ledger row (the reservation first: the ledger references it).
            var now = await BillingClock.NowAsync(db, ct).ConfigureAwait(false);
            var quantity = request.Quantity;
            await UpdateAccountAsync(account.Id, reservedDelta: quantity, committedDelta: 0, ct).ConfigureAwait(false);
            var reservation = new UsageReservationRow
            {
                Id = Guid.CreateVersion7(now),
                WorkspaceId = workspaceId,
                UsageAccountId = account.Id,
                ResourceId = request.ResourceId,
                IdempotencyKey = request.OperationKey,
                Admission = admission,
                Quantity = quantity,
                Status = Reserved,
                Version = 1,
                CreatedAt = now,
            };
            await SaveAsync(reservation, ct).ConfigureAwait(false);
            await SaveAsync(Ledger(workspaceId, account.Id, reservation.Id, $"r:{request.OperationKey}", 0, quantity, Reserved, now), ct).ConfigureAwait(false);
            return new UsageReservationOutcome(ReservationResult.Reserved, reservation.Id);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> CommitAsync(string operationKey, CancellationToken cancellationToken) =>
        TransitionAsync(operationKey, commit: true, cancellationToken);

    public Task<bool> ReleaseAsync(string operationKey, CancellationToken cancellationToken) =>
        TransitionAsync(operationKey, commit: false, cancellationToken);

    private async Task<bool> TransitionAsync(string operationKey, bool commit, CancellationToken cancellationToken)
    {
        ValidateKey(operationKey);
        var workspaceId = Enter(cancellationToken);
        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            // 1. The reservation, read unlocked, with its account's dimension (an unknown key is a programming error).
            var found = await (
                    from r in db.UsageReservations.AsNoTracking()
                    join a in db.UsageAccounts.AsNoTracking() on r.UsageAccountId equals a.Id
                    where r.IdempotencyKey == operationKey
                    select new { r.Id, r.UsageAccountId, r.Quantity, a.Dimension })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Unknown operation key.");

            // 2. Lock the account (in the dimension order), then the reservation; re-check the status under both locks.
            EnterDimension(found.Dimension);
            var account = await LockAccountAsync(workspaceId, found.Dimension, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The reservation's account is not visible.");
            if (account.Id != found.UsageAccountId)
            {
                throw new InvalidOperationException("The locked account is not the reservation's account."); // security review L-3
            }
            var status = await LockReservationAsync(workspaceId, found.Id, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The reservation is not visible.");

            string next;
            long committedDelta, reservedDelta;
            if (commit)
            {
                switch (status)
                {
                    case Committed:
                        return false;
                    case Reserved:
                        (next, committedDelta, reservedDelta) = (Committed, found.Quantity, -found.Quantity);
                        break;
                    default:
                        throw new InvalidOperationException("A released or expired reservation cannot be committed.");
                }
            }
            else
            {
                switch (status)
                {
                    case Released:
                        return false;
                    case Reserved:
                        (next, committedDelta, reservedDelta) = (Released, 0, -found.Quantity);
                        break;
                    case Committed:
                        (next, committedDelta, reservedDelta) = (Released, -found.Quantity, 0);
                        break;
                    default:
                        throw new InvalidOperationException("An expired reservation cannot be released.");
                }
            }

            // 3. A conditional status change, a relative counter update and the ledger row.
            var changed = await db.UsageReservations
                .Where(r => r.Id == found.Id && r.Status == status)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, next).SetProperty(r => r.Version, r => r.Version + 1), ct)
                .ConfigureAwait(false);
            if (changed != 1)
            {
                throw new InvalidOperationException("The reservation changed under its lock.");
            }

            await UpdateAccountAsync(account.Id, reservedDelta, committedDelta, ct).ConfigureAwait(false);
            var now = await BillingClock.NowAsync(db, ct).ConfigureAwait(false);
            var prefix = commit ? "c:" : "x:";
            await SaveAsync(Ledger(workspaceId, account.Id, found.Id, prefix + operationKey, committedDelta, reservedDelta, next, now), ct)
                .ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private Guid Enter(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return unitOfWork.IsActive && scope.WorkspaceId is { } id
            ? id
            : throw new InvalidOperationException("Quota reservations run only inside the operation's tenant unit of work.");
    }

    /// <summary>
    /// Refuses, before any lock, a dimension that comes before one this port already locked in the same transaction
    /// (design §5.7); the same dimension again, or a later one, is allowed.
    /// </summary>
    private void EnterDimension(string dimension)
    {
        var transaction = db.Database.CurrentTransaction?.TransactionId
            ?? throw new InvalidOperationException("Quota reservations run only inside the operation's tenant unit of work.");
        var rank = Array.IndexOf(LockOrder, dimension);
        if (rank < 0)
        {
            throw new InvalidOperationException("Unknown quota dimension.");
        }

        if (_lockedUpTo is { } held && held.Transaction == transaction)
        {
            if (rank < held.Rank)
            {
                throw new InvalidOperationException(
                    "Quota dimensions are locked in the order seats, active collections, storage within one transaction.");
            }
        }

        _lockedUpTo = (transaction, rank);
    }

    private static void ValidateKey(string operationKey)
    {
        ArgumentNullException.ThrowIfNull(operationKey);
        if (operationKey.Length is 0 or > MaxOperationKeyLength || operationKey.AsSpan().ContainsAnyExcept(OperationKeyCharacters))
        {
            throw new ArgumentException("The operation key must match ^[A-Za-z0-9:._-]{1,176}$.", nameof(operationKey));
        }
    }

    /// <summary>RS-54: the account row of one dimension, <c>FOR NO KEY UPDATE</c> (the first quota lock; design §5.7).</summary>
    private async Task<LockedAccount?> LockAccountAsync(Guid workspaceId, string dimension, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<LockedAccount>($"""
            SELECT id AS "Id", committed AS "Committed", reserved AS "Reserved"
            FROM billing.usage_accounts
            WHERE workspace_id = {workspaceId} AND dimension = {dimension}
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count == 1 ? rows[0] : null;
    }

    /// <summary>RS-55: one reservation row, <c>FOR NO KEY UPDATE</c>, only while its account is locked.</summary>
    private async Task<string?> LockReservationAsync(Guid workspaceId, Guid reservationId, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT status AS "Value"
            FROM billing.usage_reservations
            WHERE workspace_id = {workspaceId} AND id = {reservationId}
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count == 1 ? rows[0] : null;
    }

    /// <summary>A relative counter update of the locked account; anything but exactly one row is a failure (security review L-2).</summary>
    private async Task UpdateAccountAsync(Guid accountId, long reservedDelta, long committedDelta, CancellationToken cancellationToken)
    {
        var changed = await db.UsageAccounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Reserved, a => a.Reserved + reservedDelta)
            .SetProperty(a => a.Committed, a => a.Committed + committedDelta)
            .SetProperty(a => a.Version, a => a.Version + 1), cancellationToken).ConfigureAwait(false);
        if (changed != 1)
        {
            throw new InvalidOperationException("The locked account was not updated.");
        }
    }

    /// <summary>Inserts one row and stops tracking it, so no stale tracked copy outlives a later set-based update.</summary>
    private async Task SaveAsync(object row, CancellationToken cancellationToken)
    {
        var entry = db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        entry.State = EntityState.Detached;
    }

    private static UsageLedgerRow Ledger(Guid workspaceId, Guid accountId, Guid reservationId, string key, long committedDelta, long reservedDelta,
        string reason, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        WorkspaceId = workspaceId,
        UsageAccountId = accountId,
        ReservationId = reservationId,
        OperationKey = key,
        CommittedDelta = committedDelta,
        ReservedDelta = reservedDelta,
        ReasonCode = reason,
        CreatedAt = now,
    };

    private sealed record LockedAccount(Guid Id, long Committed, long Reserved);
}
