namespace DocRelay.BuildingBlocks.Application.Tenancy;

/// <summary>
/// The workspace that the current unit of work (request, recipient grant or job) is authorized for.
/// Null means "no tenant scope"; tenant persistence then fails closed (SAD §06, Database Design §02).
/// </summary>
public interface IWorkspaceScope
{
    Guid? WorkspaceId { get; }

    bool HasWorkspace => WorkspaceId.HasValue;
}
