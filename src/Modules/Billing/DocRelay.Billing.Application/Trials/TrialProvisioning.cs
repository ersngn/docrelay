using DocRelay.Billing.Domain.Subscriptions;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Billing.Application.Trials;

/// <summary>The price a trial references: the trial plan version's monthly price of a region, valid now (design §5.3 step 4).</summary>
public sealed record TrialPrice(Guid PriceId, Guid PlanVersionId, int ActiveCollectionLimit, int SeatLimit, long StorageLimitBytes, string Features);

/// <summary>
/// Billing-owned persistence of trial provisioning. Every member runs in the caller's tenant unit of work (the delivery's
/// <c>CompleteJob</c> transaction), touches <c>billing.*</c> only and fails closed without a unit of work or a scope.
/// </summary>
public interface ITrialProvisioningStore
{
    /// <summary>True when <b>any</b> subscription exists for the entered workspace (one internal trial ever, design §5.3 step 2).</summary>
    Task<bool> AnySubscriptionAsync(CancellationToken cancellationToken);

    /// <summary>The trial plan version's monthly price of <paramref name="region"/> valid at <paramref name="now"/>, or null.</summary>
    Task<TrialPrice?> FindTrialPriceAsync(string region, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The database time (<c>clock_timestamp()</c>, standards §14).</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>Inserts the subscription, the entitlement snapshot, the three accounts and the owner-seat ledger row (step 6).</summary>
    Task InsertTrialAsync(TrialPrice price, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// The <c>billing.trial-provisioning</c> consumer of <see cref="WorkspaceCreated"/> (B01 design §5.3, ADR-015 §7): every
/// workspace gets exactly one internal 14-day trial, ever. The F04 runtime stores the inbox row and this effect in one tenant
/// transaction scoped to the verified delivery workspace; a failure result or an exception rolls both back, so the job retries
/// and then dead-letters (fail-closed: the workspace stays unprovisioned; repair per ADR-015 A10). It is not a port
/// implementation and is the only Billing caller of a Workspaces port (ADR-019 §2.5.6). It emits no audit and no event.
/// </summary>
public sealed class TrialProvisioningHandler(ITrialProvisioningStore store, IWorkspaceBillingProfileQuery profiles)
    : IIntegrationEventHandler<WorkspaceCreated>
{
    public const string Consumer = "billing.trial-provisioning";

    public async Task<Result<bool>> HandleAsync(IntegrationEventContext context, WorkspaceCreated payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(payload);

        // Step 1: the payload must name the verified delivery workspace; otherwise nothing is written (PV-7).
        if (payload.WorkspaceId == Guid.Empty || payload.WorkspaceId != context.WorkspaceId)
        {
            return new Error(ErrorCodes.DomainValidationFailed);
        }

        // Step 2: redelivery, a new event id for a provisioned workspace, or an ended trial: no second trial.
        if (await store.AnySubscriptionAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Step 3: the declared billing country of the entered workspace, read once.
        var profile = await profiles.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (profile is null || string.IsNullOrWhiteSpace(profile.BillingCountry))
        {
            return new Error(ErrorCodes.DomainValidationFailed);
        }

        // Steps 4 and 5: the region's trial price valid at the database time; none means retry, then dead-letter (PV-5).
        var region = BillingRegions.RegionFor(profile.BillingCountry);
        var now = await store.NowAsync(cancellationToken).ConfigureAwait(false);
        var price = await store.FindTrialPriceAsync(region, now, cancellationToken).ConfigureAwait(false);
        if (price is null)
        {
            return new Error(ErrorCodes.DomainValidationFailed);
        }

        // Steps 6 and 7: a concurrent duplicate violates a unique index, rolls back and retries to step 2's no-op (PV-3).
        await store.InsertTrialAsync(price, now, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
