namespace DocRelay.Automation.Domain.Notifications;

/// <summary>The stored form of <see cref="DeliveryStatus"/>.</summary>
public static class DeliveryStatuses
{
    public static string ToWire(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Queued => "queued",
        DeliveryStatus.Sending => "sending",
        DeliveryStatus.Sent => "sent",
        DeliveryStatus.Delivered => "delivered",
        DeliveryStatus.Bounced => "bounced",
        DeliveryStatus.Failed => "failed",
        DeliveryStatus.Suppressed => "suppressed",
        DeliveryStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static DeliveryStatus FromWire(string value) => value switch
    {
        "queued" => DeliveryStatus.Queued,
        "sending" => DeliveryStatus.Sending,
        "sent" => DeliveryStatus.Sent,
        "delivered" => DeliveryStatus.Delivered,
        "bounced" => DeliveryStatus.Bounced,
        "failed" => DeliveryStatus.Failed,
        "suppressed" => DeliveryStatus.Suppressed,
        "cancelled" => DeliveryStatus.Cancelled,
        _ => throw new InvalidOperationException("Unknown delivery status."),
    };

    /// <summary>A final notification keeps no secret and is never changed again by N01.</summary>
    public static bool IsFinal(DeliveryStatus status) => status is not (DeliveryStatus.Queued or DeliveryStatus.Sending);
}
