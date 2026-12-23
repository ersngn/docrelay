namespace DocRelay.Automation.Contracts;

/// <summary>The outcome of queueing; <see cref="NotificationId"/> is set for <see cref="InvitationQueueStatus.Queued"/> only.</summary>
public sealed record InvitationQueueResult(InvitationQueueStatus Status, Guid? NotificationId);
