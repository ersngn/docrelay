using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>
/// The database-only job at the end of a payload's lifetime (N01 design §4.4). A notification it cannot find is a failure, never a success: the job then
/// ends dead with event 46012 instead of claiming an erasure that did not happen.
/// </summary>
internal sealed class NotificationExpiryJob(DeliveryRecorder recorder) : IDatabaseJobHandler
{
    public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        return await recorder.ExpireAsync(job.ResourceId, cancellationToken).ConfigureAwait(false) ? true : Error.NotFound;
    }
}
