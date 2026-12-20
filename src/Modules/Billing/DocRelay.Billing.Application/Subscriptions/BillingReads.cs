using System.Globalization;
using DocRelay.Billing.Domain.Subscriptions;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Billing.Application.Subscriptions;

/// <summary>getSubscription (BUS-18, <c>billing.read</c>): the route id is a selector, never authority.</summary>
public sealed record GetSubscriptionQuery(Guid WorkspaceId) : IQuery<SubscriptionDetails>;

/// <summary>listEligiblePrices (BUS-18, <c>billing.read</c>).</summary>
public sealed record ListEligiblePricesQuery(Guid WorkspaceId, PageRequest Page) : IQuery<Page<PriceDetails>>;

/// <summary>getUsage (BUS-18, BUS-01, <c>billing.usage</c>): the authoritative counters of the workspace.</summary>
public sealed record GetUsageQuery(Guid WorkspaceId) : IQuery<UsageDetails>;

/// <summary>One <c>UsageItem</c>: the entitlement limit and the committed and reserved counters of a dimension.</summary>
public sealed record UsageItemDetails(string Dimension, long Limit, long Committed, long Reserved);

/// <summary>The <c>UsageView</c> fields: no items when the workspace is unprovisioned; <see cref="AsOf"/> is the database time.</summary>
public sealed record UsageDetails(IReadOnlyList<UsageItemDetails> Items, DateTimeOffset AsOf);

/// <summary>The stored state of the workspace's open subscription and the database time read with it.</summary>
public sealed record SubscriptionSnapshot(
    Guid Id, string Status, Guid PriceId, string Region, DateTimeOffset PeriodEnd, DateTimeOffset? TrialEnd, DateTimeOffset? EndedAt,
    bool CancelAtPeriodEnd, DateTimeOffset? GraceUntil, long Version, DateTimeOffset Now);

/// <summary>The <c>SubscriptionView</c> fields (design §5.8): <see cref="Status"/> is the effective status (§5.4).</summary>
public sealed record SubscriptionDetails(
    Guid Id, string Status, Guid PriceId, DateTimeOffset PeriodEnd, bool CancelAtPeriodEnd, DateTimeOffset? GraceUntil, long Version)
{
    public string EntityTag { get; init; } = "";
}

/// <summary>A <c>PriceView</c> row.</summary>
public sealed record PriceDetails(
    Guid Id, Guid PlanVersionId, string PlanName, string Region, string Currency, string Interval, long AmountMinor,
    int ActiveCollections, int Seats, long StorageBytes);

/// <summary>Billing-owned reads in the request's read-only tenant transaction (<c>billing.*</c> only).</summary>
public interface IBillingReadStore
{
    /// <summary>The open subscription of the entered workspace with the database time, or null when unprovisioned.</summary>
    Task<SubscriptionSnapshot?> ReadSubscriptionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Prices of active plans and published revisions (<c>published_at</c> set and not in the future) in <paramref name="region"/>, valid at the database time, ordered by
    /// (amount, id) after <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<PriceDetails>> ListEligiblePricesAsync(string region, KeysetPosition? after, int take, CancellationToken cancellationToken);

    /// <summary>
    /// The three counters with their entitlement limits, in the order seats, active collections, storage, read in one statement,
    /// and the database time read after it (<c>asOf</c>); no items when there is no entitlement.
    /// </summary>
    Task<UsageDetails> ReadUsageAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The <c>billing.read</c> and <c>billing.usage</c> authorizer (permission matrix: Owner, Admin): the caller's current membership, read through
/// <see cref="IWorkspaceAccessQuery"/>, must be active in an active workspace (else 404: non-member, inactive member, suspended
/// or foreign workspace) and its role Owner or Admin (else 403). An explicit role list, never <c>MayWrite</c> (AZ-1).
/// </summary>
public sealed class BillingReadAuthorizer(IWorkspaceAccessQuery access)
    : IRequestAuthorizer<GetSubscriptionQuery>, IRequestAuthorizer<ListEligiblePricesQuery>, IRequestAuthorizer<GetUsageQuery>
{
    public Task<AuthorizationDecision> AuthorizeAsync(GetSubscriptionQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(ListEligiblePricesQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, cancellationToken);

    /// <summary><c>billing.usage</c> has the same roles as <c>billing.read</c> (Owner, Admin; permission matrix).</summary>
    public Task<AuthorizationDecision> AuthorizeAsync(GetUsageQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, cancellationToken);

    /// <summary>The roles of <c>billing.read</c> and <c>billing.usage</c> (API Specification §permissions).</summary>
    public static bool MayReadBilling(string role) => role is "owner" or "admin";

    private async Task<AuthorizationDecision> DecideAsync(Guid? workspaceId, CancellationToken cancellationToken)
    {
        if (workspaceId is not { } id || id == Guid.Empty)
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        var membership = await access.FindForCurrentUserAsync(id, cancellationToken).ConfigureAwait(false);
        if (membership is not { IsActiveMemberOfActiveWorkspace: true })
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        return MayReadBilling(membership.Role) ? AuthorizationDecision.AllowWorkspace(id) : AuthorizationDecision.Deny(Error.Forbidden);
    }
}

/// <summary>
/// getSubscription (design §5.8): the open subscription with its effective status (an expired trial reads <c>expired</c>), 404
/// when the workspace is unprovisioned. The ETag is a strong hash of (id, version, effective status), so it changes when the
/// trial expires (SB-1).
/// </summary>
public sealed class GetSubscriptionHandler(IBillingReadStore store) : IQueryHandler<GetSubscriptionQuery, SubscriptionDetails>
{
    public const string ResourceType = "billing_subscription";

    public async Task<Result<SubscriptionDetails>> HandleAsync(GetSubscriptionQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var snapshot = await store.ReadSubscriptionAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return Error.NotFound;
        }

        var status = EffectiveAccess.WireStatus(snapshot.Status, snapshot.TrialEnd, snapshot.EndedAt, snapshot.Now);
        return new SubscriptionDetails(snapshot.Id, status, snapshot.PriceId, snapshot.PeriodEnd, snapshot.CancelAtPeriodEnd,
            snapshot.GraceUntil, snapshot.Version)
        {
            EntityTag = EntityTag.For(ResourceType, snapshot.Id, ActorAudience.Business, $"s:{status}", snapshot.Version),
        };
    }
}

/// <summary>
/// listEligiblePrices (design §5.8): prices of active plans in the subscription's region, valid now, in stable (amount, id) order
/// with the scoped cursor. Under OD-B01-1 (b) every seeded plan is inactive, so the page is empty; an unprovisioned workspace also
/// gets an empty page. The locale never selects a region (PR-2).
/// </summary>
public sealed class ListEligiblePricesHandler(IBillingReadStore store, ICursorProtector cursors, IWorkspaceScope scope, ICurrentActor actor)
    : IQueryHandler<ListEligiblePricesQuery, Page<PriceDetails>>
{
    public const string ListName = "billing_prices";
    public const string Sort = "amount_minor.asc,id.asc";

    public async Task<Result<Page<PriceDetails>>> HandleAsync(ListEligiblePricesQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var subscription = await store.ReadSubscriptionAsync(cancellationToken).ConfigureAwait(false);
        var region = subscription?.Region;
        var binding = CursorBinding.ForCurrent(scope, actor, ListName,
            FilterDigest.Compute([new("region", region ?? "")]), Sort);
        var start = CursorPaging.Start(cursors, query.Page, binding);
        if (!start.IsSuccess)
        {
            return start.Error;
        }

        if (region is null)
        {
            return new Page<PriceDetails>([], null);
        }

        var rows = await store.ListEligiblePricesAsync(region, start.Value, query.Page.Limit + 1, cancellationToken).ConfigureAwait(false);
        return CursorPaging.ToPage(rows, query.Page.Limit, static p => PricePosition.Of(p.AmountMinor, p.Id), cursors, binding);
    }
}

/// <summary>getUsage (design §5.8): the counters as they are, read-only; <c>items: []</c> when unprovisioned.</summary>
public sealed class GetUsageHandler(IBillingReadStore store) : IQueryHandler<GetUsageQuery, UsageDetails>
{
    public async Task<Result<UsageDetails>> HandleAsync(GetUsageQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await store.ReadUsageAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The keyset position of a price: the amount (bounded by <c>ck_prices_amount</c> to 10¹⁵ minor units) as ticks after the Unix
/// epoch, and the id. Exact and order-preserving for every stored amount.
/// </summary>
public static class PricePosition
{
    public static KeysetPosition Of(long amountMinor, Guid id) =>
        new(DateTimeOffset.UnixEpoch.AddTicks(amountMinor), id);

    public static long AmountOf(KeysetPosition position) => (position.Timestamp - DateTimeOffset.UnixEpoch).Ticks;

    public static string Format(long amount) => amount.ToString(CultureInfo.InvariantCulture);
}
