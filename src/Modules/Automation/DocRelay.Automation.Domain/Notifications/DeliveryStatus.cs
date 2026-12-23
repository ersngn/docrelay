namespace DocRelay.Automation.Domain.Notifications;

/// <summary>
/// The stored state of a notification and of one delivery attempt (Database Design <c>delivery_status</c>). N01 writes queued, sending,
/// sent, bounced and failed; <see cref="Delivered"/> and <see cref="Suppressed"/> belong to N03, <see cref="Cancelled"/> to A01.
/// </summary>
public enum DeliveryStatus
{
    Queued,

    /// <summary>Handed to the provider call; for an attempt, its marker is open.</summary>
    Sending,

    /// <summary>The provider accepted the message. Not delivery to the mailbox.</summary>
    Sent,

    Delivered,
    Bounced,
    Failed,
    Suppressed,
    Cancelled,
}
