namespace DocRelay.Automation.Application.Invitations.Queueing;

/// <summary>The producer's view of <c>automation.notifications</c>, in the caller's tenant unit of work.</summary>
public interface INotificationQueueStore
{
    /// <summary>Whether a notification with this business key exists in the workspace, whatever its state.</summary>
    Task<bool> ExistsAsync(string businessKey, CancellationToken cancellationToken);

    /// <summary>The database's time.</summary>
    Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken);

    /// <summary>Inserts the queued notification; a second one with the same key violates the unique constraint.</summary>
    Task InsertAsync(NewNotification notification, CancellationToken cancellationToken);
}
