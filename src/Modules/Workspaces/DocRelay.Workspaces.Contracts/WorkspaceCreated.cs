namespace DocRelay.Workspaces.Contracts;

/// <summary>
/// Integration event <see cref="Name"/> v1 (ADR-015 §5 phase B): a workspace and its first owner were created, atomically
/// with the event. B01 consumes it to provision trials (ADR-015 §7). Identifiers only: no name, email or other user text.
/// </summary>
public sealed record WorkspaceCreated(Guid WorkspaceId, Guid OwnerUserId, DateTimeOffset OccurredAt)
{
    public const string Name = "workspaces.workspace_created";

    public const int SchemaVersion = 1;
}
