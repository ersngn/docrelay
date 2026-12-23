using DocRelay.Automation.Contracts;
using DocRelay.Automation.Domain.Invitations;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.Automation.Application.Invitations.Queueing;

/// <summary>
/// The producer of invitation emails (N01 design §4.2), registered by the API host only. Everything it writes, the notification and both of its
/// jobs, is part of the caller's tenant unit of work. It obeys the port rules of ADR-019 §2.5 (Amendment A1): it answers from Automation's own
/// data, schedules only the module's own jobs and locates no service.
/// </summary>
public sealed class InvitationNotifications(INotificationQueueStore store, IInvitationPayloadProtector protector, IJobScheduler jobs, ITenantUnitOfWork unitOfWork,
    IWorkspaceScope scope) : IInvitationNotifications
{
    public async Task<InvitationQueueResult> QueueAsync(InvitationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!unitOfWork.IsActive || scope.WorkspaceId is not { } workspaceId)
        {
            throw new InvalidOperationException("An invitation is queued only inside the tenant unit of work of the change it belongs to.");
        }

        InvitationRequestCheck.Require(request);
        var key = InvitationRules.BusinessKey(request.CollectionId, request.LinkEpoch);
        if (await store.ExistsAsync(key, cancellationToken).ConfigureAwait(false))
        {
            return new InvitationQueueResult(InvitationQueueStatus.Duplicate, null);
        }

        var now = await store.NowAsync(cancellationToken).ConfigureAwait(false);
        InvitationRequestCheck.Require(request.LinkExpiresAt > now, nameof(request.LinkExpiresAt));
        var expiresAt = InvitationRules.PayloadExpiresAt(now, request.LinkExpiresAt);
        var id = Guid.CreateVersion7(now);
        var content = new InvitationContent(request.Secret.Value, request.BusinessName, request.DueAt, request.TimeZoneId, request.RecipientEmail, request.Locale, expiresAt);
        if (protector.TryProtect(new NotificationBinding(workspaceId, id, InvitationRules.Kind), content) is not { } payload)
        {
            return new InvitationQueueResult(InvitationQueueStatus.Unavailable, null);
        }

        await store.InsertAsync(new NewNotification(id, workspaceId, request.CollectionId, InvitationRules.Kind, request.RecipientEmail, request.Locale, key, payload, expiresAt),
            cancellationToken).ConfigureAwait(false);
        await jobs.ScheduleAsync(NotificationJobs.SendInvitation, id, now, cancellationToken).ConfigureAwait(false);
        await jobs.ScheduleAsync(NotificationJobs.ExpireNotification, id, expiresAt, cancellationToken).ConfigureAwait(false);
        return new InvitationQueueResult(InvitationQueueStatus.Queued, id);
    }
}
