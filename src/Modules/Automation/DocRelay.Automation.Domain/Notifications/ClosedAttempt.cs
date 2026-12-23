namespace DocRelay.Automation.Domain.Notifications;

/// <summary>The end of one open attempt marker.</summary>
public sealed record ClosedAttempt(int AttemptNo, DeliveryStatus Status, string? Code);
