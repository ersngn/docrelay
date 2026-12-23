using DocRelay.Automation.Application.Invitations.Queueing;
using DocRelay.Automation.Domain.Notifications;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Automation.Infrastructure.Persistence;

/// <summary>The producer's side of <c>automation.notifications</c>: one EF insert of the granted columns, joined to the caller's unit of work.</summary>
internal sealed class NotificationQueueStore(AutomationDbContext db) : INotificationQueueStore
{
    public Task<bool> ExistsAsync(string businessKey, CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => db.Notifications.AsNoTracking().AnyAsync(n => n.DedupKey == businessKey, ct), cancellationToken);

    public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) =>
        db.ExecuteInTenantTransactionAsync(ct => AutomationClock.NowAsync(db, ct), cancellationToken);

    public Task InsertAsync(NewNotification notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return db.ExecuteInTenantTransactionAsync(async ct =>
        {
            db.Notifications.Add(new NotificationRow
            {
                Id = notification.Id,
                WorkspaceId = notification.WorkspaceId,
                CollectionId = notification.CollectionId,
                Kind = notification.Kind,
                DeliveryAddress = notification.RecipientEmail,
                Locale = notification.Locale,
                Status = DeliveryStatuses.ToWire(DeliveryStatus.Queued),
                DedupKey = notification.BusinessKey,
                ProtectedPayload = notification.ProtectedPayload,
                PayloadExpiresAt = notification.PayloadExpiresAt,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // before the jobs: a duplicate key fails here
        }, cancellationToken);
    }
}
