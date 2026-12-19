using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Contracts;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Workspaces.Infrastructure.Access;

/// <summary>
/// <see cref="IWorkspaceAccessQuery"/> over the existing control-plane directory read (<see cref="IMembershipDirectory"/> in a
/// rollback-only <c>ForUser</c> transaction for the verified business user of the request).
/// </summary>
internal sealed class WorkspaceAccessQuery(IMembershipDirectory directory, IControlPlaneTransaction transaction, ICurrentActor actor)
    : IWorkspaceAccessQuery
{
    public async Task<WorkspaceAccess?> FindForCurrentUserAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        if (workspaceId == Guid.Empty || BusinessUser.IdOf(actor) is not { } userId)
        {
            return null;
        }

        var membership = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(userId), async ct =>
            TransactionOutcome.Rollback(await directory.FindAsync(userId, workspaceId, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return membership is null ? null : new WorkspaceAccess(membership.Role, membership.MembershipStatus, membership.WorkspaceStatus);
    }
}

/// <summary>
/// <see cref="IWorkspaceMembershipGuard"/>: RS-37 (<c>SELECT role, status … FOR SHARE</c> on the caller's membership row, under
/// <c>tenant_scope</c>) and the registry status read (EF, plain SELECT), both through <see cref="WorkspacesDbContext"/> joined to
/// the active tenant unit of work of the operation. <c>FOR SHARE</c> needs the runtime role's existing column UPDATE grant on
/// memberships; no grant was added. The registry is read, not locked (design §5.3); since W02 the runtime role holds a column
/// UPDATE on five registry columns (never <c>status</c>, ADR-023) and could lock the row, but this guard never does.
/// </summary>
internal sealed class WorkspaceMembershipGuard(
    WorkspacesDbContext db, ITenantUnitOfWork unitOfWork, IWorkspaceScope scope, ICurrentActor actor) : IWorkspaceMembershipGuard
{
    public async Task<MembershipGuardResult> RevalidateWriteAsync(CancellationToken cancellationToken)
    {
        if (!unitOfWork.IsActive)
        {
            throw new InvalidOperationException("The membership guard runs only inside the operation's tenant unit of work.");
        }

        var workspaceId = scope.WorkspaceId ?? throw new InvalidOperationException("The membership guard needs an entered workspace scope.");
        var userId = BusinessUser.IdOf(actor) ?? throw new InvalidOperationException("The membership guard needs a business user.");

        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var memberships = await db.Database.SqlQuery<LockedMembership>(
                    $"SELECT role AS \"Role\", status AS \"Status\" FROM workspace.memberships WHERE workspace_id = {workspaceId} AND user_id = {userId} FOR SHARE")
                .ToListAsync(ct).ConfigureAwait(false);
            if (memberships is not [{ Status: WorkspaceAccess.Active } membership])
            {
                return MembershipGuardResult.NotFound;
            }

            var workspaceStatus = await db.Registry.AsNoTracking()
                .Where(w => w.Id == workspaceId)
                .Select(static w => (WorkspaceRegistryStatus?)w.Status)
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (workspaceStatus != WorkspaceRegistryStatus.Active)
            {
                return MembershipGuardResult.NotFound;
            }

            return new WorkspaceAccess(membership.Role, membership.Status, WorkspaceAccess.Active).MayWrite
                ? MembershipGuardResult.Allowed
                : MembershipGuardResult.Forbidden;
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record LockedMembership(string Role, string Status);
}

internal static class BusinessUser
{
    /// <summary>The verified business user id of the request, or null for any other caller (never request data).</summary>
    public static Guid? IdOf(ICurrentActor actor) =>
        actor is { IsAuthenticated: true, Audience: ActorAudience.Business } && Guid.TryParse(actor.SubjectId, out var id) && id != Guid.Empty
            ? id
            : null;
}
