using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.Automation.Domain.Notifications;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Automation.Infrastructure.Persistence;

/// <summary>
/// The Worker's side of <c>automation.notifications</c> and <c>automation.delivery_attempts</c> (N01 design §4.5), joined to the job command's tenant
/// unit of work and failing closed without one: a lock taken in a transaction of its own would protect nothing. Every write names the rows it changes
/// and the state they must still have; anything but exactly one row fails and rolls the command back.
/// </summary>
internal sealed class NotificationDeliveryStore(AutomationDbContext db, ITenantUnitOfWork unitOfWork) : INotificationDeliveryStore
{
    /// <summary>The provider of every N01 attempt (Database Design <c>delivery_attempts.provider</c>).</summary>
    public const string SmtpProvider = "smtp";

    private static readonly string Queued = DeliveryStatuses.ToWire(DeliveryStatus.Queued);
    private static readonly string Sending = DeliveryStatuses.ToWire(DeliveryStatus.Sending);

    private sealed record LockedNotification(string Status, string? LastErrorCode);

    public Task<DeliveryState?> LockAsync(Guid notificationId, CancellationToken cancellationToken) =>
        JoinedAsync(async ct =>
        {
            var locked = (await db.Database.SqlQuery<LockedNotification>($"""
                SELECT status AS "Status", last_error_code AS "LastErrorCode" FROM automation.notifications WHERE id = {notificationId} FOR UPDATE
                """).ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
            if (locked is null)
            {
                return null;
            }

            // A statement of its own, after the lock: it sees what the transaction we may have waited for committed.
            var open = await db.DeliveryAttempts.AsNoTracking().Where(a => a.NotificationId == notificationId && a.Status == Sending)
                .Select(static a => (int?)a.AttemptNo).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            return new DeliveryState(DeliveryStatuses.FromWire(locked.Status), locked.LastErrorCode, open);
        }, cancellationToken);

    public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) => JoinedAsync(ct => AutomationClock.NowAsync(db, ct), cancellationToken);

    public Task<StoredInvitation> ReadInvitationAsync(Guid notificationId, CancellationToken cancellationToken) =>
        JoinedAsync(async ct =>
        {
            var row = await db.Notifications.AsNoTracking().Where(n => n.Id == notificationId)
                .Select(static n => new { n.WorkspaceId, n.Kind, n.DeliveryAddress, n.Locale, n.PayloadExpiresAt, n.ProtectedPayload })
                .SingleAsync(ct).ConfigureAwait(false);
            return row is { PayloadExpiresAt: { } expiresAt, ProtectedPayload: { } payload }
                ? new StoredInvitation(new NotificationBinding(row.WorkspaceId, notificationId, row.Kind), row.DeliveryAddress, row.Locale, expiresAt, payload)
                : throw new InvalidOperationException("Only a notification that is not final has a payload.");
        }, cancellationToken);

    public Task OpenAttemptAsync(Guid workspaceId, Guid notificationId, int attemptNo, CancellationToken cancellationToken) =>
        JoinedAsync(async ct =>
        {
            db.DeliveryAttempts.Add(new DeliveryAttemptRow
            {
                Id = Guid.CreateVersion7(),
                WorkspaceId = workspaceId,
                NotificationId = notificationId,
                AttemptNo = attemptNo,
                Provider = SmtpProvider,
                Status = Sending,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return RequireOne(await db.Notifications.Where(n => n.Id == notificationId && n.Status == Queued)
                .ExecuteUpdateAsync(static s => s.SetProperty(n => n.Status, Sending), ct).ConfigureAwait(false));
        }, cancellationToken);

    public Task ApplyAsync(Guid notificationId, RecordingDecision decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return decision.Status is not { } status
            ? Task.CompletedTask // already final: never changed
            : JoinedAsync(async ct =>
            {
                var now = await AutomationClock.NowAsync(db, ct).ConfigureAwait(false);
                if (decision.Attempt is { } attempt)
                {
                    var ended = DeliveryStatuses.ToWire(attempt.Status);
                    RequireOne(await db.DeliveryAttempts.Where(a => a.NotificationId == notificationId && a.AttemptNo == attempt.AttemptNo && a.Status == Sending)
                        .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, ended).SetProperty(a => a.ErrorCode, attempt.Code).SetProperty(a => a.FinishedAt, now), ct)
                        .ConfigureAwait(false));
                }

                var next = DeliveryStatuses.ToWire(status);
                return RequireOne(await db.Notifications.Where(n => n.Id == notificationId && (n.Status == Queued || n.Status == Sending))
                    .ExecuteUpdateAsync(s =>
                    {
                        s.SetProperty(n => n.Status, next).SetProperty(n => n.LastErrorCode, decision.Code);
                        if (DeliveryStatuses.IsFinal(status))
                        {
                            s.SetProperty(n => n.ProtectedPayload, (byte[]?)null);
                        }

                        if (status == DeliveryStatus.Sent)
                        {
                            s.SetProperty(n => n.SentAt, now);
                        }
                    }, ct).ConfigureAwait(false));
            }, cancellationToken);
    }

    private Task<T> JoinedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) =>
        unitOfWork.IsActive
            ? db.ExecuteInTenantTransactionAsync(work, cancellationToken)
            : throw new InvalidOperationException("A delivery is recorded only inside a job command's tenant unit of work.");

    private static bool RequireOne(int rows) =>
        rows == 1 ? true : throw new InvalidOperationException("The notification or its attempt is not in the expected state.");
}
