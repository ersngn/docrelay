using DocRelay.Automation.Domain.Notifications;
using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>
/// Records what became of a notification, always by the one <see cref="RecordingRule"/> and under the notification's row lock. It needs no payload, no
/// key and no provider, so nothing a payload contains can keep a finalization or an expiry from ending (N01 design §4.5, rule 5 of the orchestrator).
/// </summary>
public sealed class DeliveryRecorder(INotificationDeliveryStore store)
{
    /// <summary>The recording of the send job: a result of <see cref="ExternalJobContext.Attempt"/>, or the job's end without one. Returns the effective
    /// result (contract: <c>IExternalJobHandler.RecordAsync</c>).</summary>
    public async Task<ExternalStepResult> RecordAsync(ExternalJobContext job, ExternalStepResult? result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        DeliveryRecording recording = result is not null
            ? new DeliveryRecording.Attempted(job.Attempt, StepResults.ToDelivery(result), job.IsLastAttempt)
            : new DeliveryRecording.Finalized(job.FinalizationCode ?? throw new InvalidOperationException("A finalization has a code."));
        if (await store.LockAsync(job.ResourceId, cancellationToken).ConfigureAwait(false) is not { } state)
        {
            return result ?? ExternalStepResult.NotAccepted(job.FinalizationCode!); // no such notification in this workspace: nothing to change
        }

        var decision = RecordingRule.Decide(state, recording);
        await store.ApplyAsync(job.ResourceId, decision, cancellationToken).ConfigureAwait(false);
        return result is not null && StepResults.ToDelivery(result) == decision.Effective ? result : StepResults.From(decision.Effective);
    }

    /// <summary>Ends a notification that is still open at the end of its payload's lifetime; false when it does not exist in this workspace.</summary>
    public async Task<bool> ExpireAsync(Guid notificationId, CancellationToken cancellationToken)
    {
        if (await store.LockAsync(notificationId, cancellationToken).ConfigureAwait(false) is not { } state)
        {
            return false;
        }

        await store.ApplyAsync(notificationId, RecordingRule.Decide(state, new DeliveryRecording.Expired()), cancellationToken).ConfigureAwait(false);
        return true;
    }
}
