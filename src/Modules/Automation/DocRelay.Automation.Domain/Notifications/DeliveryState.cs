namespace DocRelay.Automation.Domain.Notifications;

/// <summary>A notification as read under its row lock.</summary>
/// <param name="Status">Its state.</param>
/// <param name="LastErrorCode">The stored reason of the last failure; null when there is none.</param>
/// <param name="OpenAttempt">The number of the attempt whose marker is open (a provider call that has no recorded result). The database allows
/// at most one.</param>
public sealed record DeliveryState(DeliveryStatus Status, string? LastErrorCode, int? OpenAttempt);
