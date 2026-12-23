using DocRelay.Automation.Domain.Invitations;
using DocRelay.Automation.Domain.Notifications;
using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>
/// Decides about one attempt to send (N01 design §4.5): it opens the attempt's durable marker and returns the composed email, or it ends the
/// attempt with a result and without a provider call. Decryption and composition come before the marker, so a marker means exactly "handed to the
/// provider call".
/// </summary>
public sealed class InvitationPreparation(INotificationDeliveryStore store, IInvitationPayloadReader payloads, IInvitationEmailComposer composer)
{
    public async Task<ExternalStepPreparation> PrepareAsync(ExternalJobContext job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (await store.LockAsync(job.ResourceId, cancellationToken).ConfigureAwait(false) is not { } state)
        {
            return ExternalStepPreparation.CannotRun;
        }

        if (DeliveryStatuses.IsFinal(state.Status))
        {
            return ExternalStepPreparation.End(StepResults.From(RecordingRule.StoredResult(state)));
        }

        if (state.OpenAttempt is not null)
        {
            return ExternalStepPreparation.End(ExternalStepResult.Unknown); // an earlier call, or this attempt's own, has no recorded result
        }

        var invitation = await store.ReadInvitationAsync(job.ResourceId, cancellationToken).ConfigureAwait(false);
        if (!InvitationRules.MaySend(await store.NowAsync(cancellationToken).ConfigureAwait(false), invitation.ExpiresAt))
        {
            return ExternalStepPreparation.End(StepResults.From(DeliveryResult.Refused(DeliveryCodes.Expired)));
        }

        var reading = payloads.Read(invitation);
        if (reading is not { Status: PayloadReadingStatus.Read, Content: { } content })
        {
            return ExternalStepPreparation.End(reading.Status == PayloadReadingStatus.KeyUnavailable
                ? ExternalStepResult.NotAccepted(DeliveryCodes.KeyUnavailable, minimumRetryDelay: InvitationRules.KeyUnavailableRetryDelay)
                : StepResults.From(DeliveryResult.Refused(DeliveryCodes.PayloadInvalid)));
        }

        var email = composer.Compose(content, job.JobId);
        await store.OpenAttemptAsync(job.WorkspaceId, job.ResourceId, job.Attempt, cancellationToken).ConfigureAwait(false);
        return ExternalStepPreparation.Proceed(email);
    }
}
