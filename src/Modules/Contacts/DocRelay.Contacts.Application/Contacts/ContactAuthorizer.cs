using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Contacts.Application.Contacts;

/// <summary>
/// The C01 permission matrix (design §4; UX-D07 Contacts resolution, owner final decision 1: the six C01 operations only).
/// An active membership in an active workspace may read the whole contact directory; Owner, Admin and Member may write it;
/// Viewer writes get 403. Every other caller (no, suspended or removed membership; inactive workspace; another workspace's id)
/// gets the same 404, so existence never leaks. The route id is a selector; authority is the current membership read through
/// <see cref="IWorkspaceAccessQuery"/>. Writes re-check inside their transaction (<see cref="IWorkspaceMembershipGuard"/>).
/// </summary>
public sealed class ContactAuthorizer(IWorkspaceAccessQuery access)
    : IRequestAuthorizer<ListContactsQuery>, IRequestAuthorizer<GetContactQuery>, IRequestAuthorizer<CreateContactCommand>,
      IRequestAuthorizer<UpdateContactCommand>, IRequestAuthorizer<ArchiveContactCommand>, IRequestAuthorizer<RestoreContactCommand>
{
    public Task<AuthorizationDecision> AuthorizeAsync(ListContactsQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: false, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(GetContactQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: false, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(CreateContactCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(UpdateContactCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(ArchiveContactCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(RestoreContactCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    private async Task<AuthorizationDecision> DecideAsync(Guid? workspaceId, bool write, CancellationToken cancellationToken)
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

        return write && !membership.MayWrite
            ? AuthorizationDecision.Deny(Error.Forbidden)
            : AuthorizationDecision.AllowWorkspace(id);
    }
}
