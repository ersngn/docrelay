namespace DocRelay.Automation.Application.Invitations;

/// <summary>
/// The row a payload is encrypted for. Only these values may become Data Protection purposes: the framework writes purposes to its own Trace log,
/// so an address must never be one (N01 design §4.4).
/// </summary>
public sealed record NotificationBinding(Guid WorkspaceId, Guid NotificationId, string Kind);
