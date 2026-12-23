namespace DocRelay.Automation.Domain.Notifications;

/// <summary>What a recording writes, and the effective result it stands for.</summary>
/// <param name="Effective">The result that decides the job, which can differ from the one passed in.</param>
/// <param name="Status">The notification's new state; null when nothing changes. Every final state erases the payload.</param>
/// <param name="Code">The notification's new reason; null for an accepted message.</param>
/// <param name="Attempt">The marker to close, if one is open.</param>
public sealed record RecordingDecision(DeliveryResult Effective, DeliveryStatus? Status, string? Code, ClosedAttempt? Attempt);
