namespace DocRelay.BuildingBlocks.Application.Tenancy;

/// <summary>
/// Per-unit-of-work (DI scope) holder of the verified workspace. Only code that has already verified
/// membership or a recipient/session grant may call <see cref="Enter"/>; a route or body WorkspaceId
/// is a selector, never authority (SAD §07). A scope cannot switch tenants once entered.
/// </summary>
public sealed class WorkspaceScope : IWorkspaceScope
{
    private Guid? _workspaceId;

    public Guid? WorkspaceId => _workspaceId;

    public bool HasWorkspace => _workspaceId.HasValue;

    public void Enter(Guid verifiedWorkspaceId)
    {
        if (verifiedWorkspaceId == Guid.Empty)
        {
            throw new ArgumentException("A verified workspace id is required.", nameof(verifiedWorkspaceId));
        }

        if (_workspaceId is { } current && current != verifiedWorkspaceId)
        {
            throw new InvalidOperationException("The workspace scope is already set to a different workspace; open a new scope instead.");
        }

        _workspaceId = verifiedWorkspaceId;
    }
}
