using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.Workspaces.Application.Workspaces;

/// <summary>GetWorkspace (BUS-17, <c>workspace.read</c>): the route id is a selector, never authority.</summary>
public sealed record GetWorkspaceQuery(Guid WorkspaceId) : IQuery<WorkspaceDetails>;

/// <summary>
/// The membership authorizer of workspace-scoped reads (ADR-015 §4): the caller's <b>current</b> membership, read through the
/// control-plane directory for the verified user, must be active and the workspace active (D-20); any role may read. Unknown,
/// non-member, suspended, removed and inactive are the same 404, so existence never leaks.
/// </summary>
public sealed class WorkspaceMemberAuthorizer(IMembershipDirectory directory, IControlPlaneTransaction transaction)
    : IRequestAuthorizer<GetWorkspaceQuery>
{
    public async Task<AuthorizationDecision> AuthorizeAsync(GetWorkspaceQuery request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (WorkspaceActor.BusinessUserId(actor) is not { } userId)
        {
            return AuthorizationDecision.Deny(Error.Forbidden);
        }

        if (request.WorkspaceId == Guid.Empty)
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        var membership = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(userId), async ct =>
            TransactionOutcome.Rollback(await directory.FindAsync(userId, request.WorkspaceId, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return membership is { IsActiveMemberOfActiveWorkspace: true }
            ? AuthorizationDecision.AllowWorkspace(request.WorkspaceId)
            : AuthorizationDecision.Deny(Error.NotFound);
    }
}

/// <summary>
/// Reads the workspace and the caller's membership in the entered scope. The membership is re-checked here under
/// <c>tenant_scope</c> (it must still be active), which narrows the window between authorization and execution; a removal
/// committed after this read cannot affect a read that already happened.
/// </summary>
public sealed class GetWorkspaceHandler(ICurrentActor actor, IWorkspaceStore store) : IQueryHandler<GetWorkspaceQuery, WorkspaceDetails>
{
    public async Task<Result<WorkspaceDetails>> HandleAsync(GetWorkspaceQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var userId = WorkspaceActor.BusinessUserId(actor) ?? throw new InvalidOperationException("The authorizer admits business users only.");
        var details = await store.ReadAsync(query.WorkspaceId, userId, cancellationToken).ConfigureAwait(false);
        return details is { MembershipStatus: WorkspaceWireValues.Active, Status: WorkspaceWireValues.Active }
            ? details
            : Error.NotFound;
    }
}
