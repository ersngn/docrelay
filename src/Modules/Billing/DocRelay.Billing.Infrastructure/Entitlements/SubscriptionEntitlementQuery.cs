using DocRelay.Billing.Contracts;
using DocRelay.Billing.Domain.Subscriptions;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Billing.Infrastructure.Entitlements;

/// <summary>
/// The production entitlement provider (B01 design §5.5; replaces ENT-00's fail-closed default, OD-B01-7). Inside the plan-gated
/// command's tenant unit of work, through <see cref="BillingDbContext"/> joined to it (same connection and transaction):
/// <list type="number">
/// <item>RS-51: the workspace's entitlement with its open subscription, <c>FOR SHARE OF e</c>, so a future entitlement writer
/// (B03: <c>FOR NO KEY UPDATE</c> on entitlements, then accounts) serializes against in-flight gated commands;</item>
/// <item>RS-52: <c>clock_timestamp()</c> after that lock (standards §14).</item>
/// </list>
/// Granted only when <see cref="EffectiveAccess"/> is Entitled and the snapshot's features list the operation; every other case
/// (no row, an expired or ended trial, an unknown status, a dimension the features do not list, <c>CreateCheckout</c>, malformed
/// features) is None. Errors propagate; nothing is cached; the constructor does no I/O. Without an active unit of work or an
/// entered workspace it throws before any data access. It answers from Billing data only (ADR-019 §2.5.6).
/// </summary>
public sealed class SubscriptionEntitlementQuery(BillingDbContext db, ITenantUnitOfWork unitOfWork, IWorkspaceScope scope) : IEntitlementQuery
{
    public async Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dimension);
        cancellationToken.ThrowIfCancellationRequested();
        if (!unitOfWork.IsActive || scope.WorkspaceId is not { } workspaceId)
        {
            throw new InvalidOperationException("Entitlements are evaluated only inside the operation's tenant unit of work.");
        }

        var (row, now) = await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var rows = await db.Database.SqlQuery<LockedEntitlement>($"""
                SELECT s.status AS "Status", s.trial_end AS "TrialEnd", s.ended_at AS "EndedAt", e.features::text AS "Features"
                FROM billing.entitlements e
                JOIN billing.subscriptions s ON s.workspace_id = e.workspace_id AND s.id = e.subscription_id
                WHERE e.workspace_id = {workspaceId} AND s.ended_at IS NULL
                FOR SHARE OF e
                """).ToListAsync(ct).ConfigureAwait(false);
            var clock = await ClockAfterLockAsync(db, ct).ConfigureAwait(false);
            return (rows.Count == 1 ? rows[0] : null, clock);
        }, cancellationToken).ConfigureAwait(false);

        if (row is null || EffectiveAccess.Of(row.Status, row.TrialEnd, row.EndedAt, now) != AccessState.Entitled)
        {
            return EntitlementDecision.None;
        }

        return PlanFeatures.GrantsOperation(row.Features, dimension.OperationName) ? EntitlementDecision.Granted : EntitlementDecision.None;
    }

    /// <summary>RS-52: the database time, read after the entitlement lock (a separate statement, so it follows any lock wait).</summary>
    private static Task<DateTimeOffset> ClockAfterLockAsync(BillingDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);

    private sealed record LockedEntitlement(string Status, DateTimeOffset? TrialEnd, DateTimeOffset? EndedAt, string Features);
}
