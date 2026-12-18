using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Workspaces.Contracts;

namespace DocRelay.Templates.Application.Templates;

/// <summary>
/// The T02 permission matrix (design §7; OD-T02-1, OD-T02-8): an active membership of an active workspace may read the whole
/// template set (<c>templates.read</c>); Owner, Admin and Member may write (<c>templates.write</c>) and read the open draft;
/// Viewer writes and draft reads get 403. Every other caller gets the same 404. Authority is the current membership read
/// through <see cref="IWorkspaceAccessQuery"/>; writes re-check inside their transaction (membership guard).
/// </summary>
public sealed class TemplateAuthorizer(IWorkspaceAccessQuery access)
    : IRequestAuthorizer<ListTemplatesQuery>, IRequestAuthorizer<GetTemplateQuery>, IRequestAuthorizer<CreateTemplateCommand>,
      IRequestAuthorizer<UpdateTemplateMetadataCommand>, IRequestAuthorizer<ReplaceTemplateFieldsCommand>,
      IRequestAuthorizer<CreateTemplateDraftCommand>, IRequestAuthorizer<MeasureTemplateVersionQuery>,
      IRequestAuthorizer<LoadTemplateVersionQuery>, IRequestAuthorizer<ListTemplateVersionMeasuresQuery>,
      IRequestAuthorizer<PublishTemplateCommand>, IRequestAuthorizer<ArchiveTemplateCommand>, IRequestAuthorizer<DuplicateTemplateCommand>
{
    public Task<AuthorizationDecision> AuthorizeAsync(ListTemplatesQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: false, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(GetTemplateQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: false, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(CreateTemplateCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(UpdateTemplateMetadataCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(ReplaceTemplateFieldsCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(CreateTemplateDraftCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(PublishTemplateCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(ArchiveTemplateCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(DuplicateTemplateCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: true, cancellationToken);

    /// <summary>The write purposes (T02 draft and latest published; T03 publish and duplicate) need <c>templates.write</c> before any reservation.</summary>
    public Task<AuthorizationDecision> AuthorizeAsync(MeasureTemplateVersionQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId,
            write: request?.Purpose is VersionPurpose.Draft or VersionPurpose.LatestPublished or VersionPurpose.PublishDraft or VersionPurpose.LatestRevision,
            cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(LoadTemplateVersionQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: request?.Purpose == VersionPurpose.Draft, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(ListTemplateVersionMeasuresQuery request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.WorkspaceId, write: false, cancellationToken);

    /// <summary>OD-T02-8: reading a draft by version id additionally needs <c>templates.write</c>; checked once the version is known.</summary>
    public async Task<bool> MayWriteAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        await access.FindForCurrentUserAsync(workspaceId, cancellationToken).ConfigureAwait(false) is { IsActiveMemberOfActiveWorkspace: true, MayWrite: true };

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

        return write && !membership.MayWrite ? AuthorizationDecision.Deny(Error.Forbidden) : AuthorizationDecision.AllowWorkspace(id);
    }
}
