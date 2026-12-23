using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>The send job's tenant side: an adapter of the Application's preparation and recording.</summary>
internal sealed class InvitationSendJob(InvitationPreparation preparation, DeliveryRecorder recorder) : IExternalJobHandler
{
    public Task<ExternalStepPreparation> PrepareAsync(ExternalJobContext job, CancellationToken cancellationToken) => preparation.PrepareAsync(job, cancellationToken);

    public Task<ExternalStepResult> RecordAsync(ExternalJobContext job, ExternalStepResult? result, CancellationToken cancellationToken) =>
        recorder.RecordAsync(job, result, cancellationToken);
}
