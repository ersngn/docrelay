using DocRelay.Automation.Domain.Notifications;

namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>
/// The Worker's view of a notification and its attempts, in the job command's tenant unit of work. Lock order (N01 design §4.5): the caller's own
/// job row, then the notification row, then the attempts. Every decision is taken after <see cref="LockAsync"/>.
/// </summary>
public interface INotificationDeliveryStore
{
    /// <summary>Locks the notification row and reads its state; null when it does not exist in this workspace. It reads no payload.</summary>
    Task<DeliveryState?> LockAsync(Guid notificationId, CancellationToken cancellationToken);

    /// <summary>The database's time; read after the lock.</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>The recipient and the encrypted payload of a notification that is not final.</summary>
    Task<StoredInvitation> ReadInvitationAsync(Guid notificationId, CancellationToken cancellationToken);

    /// <summary>Writes the durable marker of an attempt and sets the notification to sending. The database refuses a second possible acceptance.</summary>
    Task OpenAttemptAsync(Guid workspaceId, Guid notificationId, int attemptNo, CancellationToken cancellationToken);

    /// <summary>Writes a recording decision: updates by id only. A final state erases the payload.</summary>
    Task ApplyAsync(Guid notificationId, RecordingDecision decision, CancellationToken cancellationToken);
}
