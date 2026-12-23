using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// ADR-016 §5, Amendment A2 "PrepareExternalStep": job row lock and attempt fence, the module's preparation (its attempt marker), lease
/// re-verification <b>under the lock</b>. A lost lease is a failure, so the marker is rolled back. The marker is durable only once this
/// command returned from a verified commit; the orchestrator calls the provider only then.
/// </summary>
public sealed class PrepareExternalStepHandler(MessagingDbContext messaging, ILeaseVerifier leases, IWorkspaceScope scope, JobTypeRegistry jobTypes, IServiceProvider services)
    : ICommandHandler<PrepareExternalStepCommand, PrepareExternalStepOutcome>
{
    public Task<Result<PrepareExternalStepOutcome>> HandleAsync(PrepareExternalStepCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var pointer = command.Pointer;
        return messaging.ExecuteInTenantTransactionAsync<Result<PrepareExternalStepOutcome>>(async ct =>
        {
            var job = await JobRows.LockAsync(messaging, pointer.JobId, ct).ConfigureAwait(false);
            if (job is null)
            {
                return Error.NotFound;
            }

            var status = JobStatuses.FromWire(job.Status);
            if (JobStatuses.IsTerminal(status))
            {
                return new PrepareExternalStepOutcome(PrepareExternalStepStatus.AlreadyTerminal, status);
            }

            if (status != JobStatus.Running || job.AttemptFence != pointer.Attempt)
            {
                return new PrepareExternalStepOutcome(PrepareExternalStepStatus.Superseded, status);
            }

            var handler = ExternalJobs.HandlerOf(jobTypes, services, job.JobType)
                ?? throw new InvalidOperationException("The job type has no external step.");
            var preparation = await handler.PrepareAsync(ExternalJobs.ContextOf(pointer, job, scope), ct).ConfigureAwait(false);
            if (!await leases.IsHeldAsync(pointer, ct).ConfigureAwait(false))
            {
                return new Error(ErrorCodes.StateConflict); // lease lost: roll the marker back, the provider is not called
            }

            return preparation switch
            {
                { Input: { } input } => new PrepareExternalStepOutcome(PrepareExternalStepStatus.Ready, status, Input: input),
                { Result: { } result } => new PrepareExternalStepOutcome(PrepareExternalStepStatus.Ended, status, Result: result),
                _ => new PrepareExternalStepOutcome(PrepareExternalStepStatus.CannotRun, status),
            };
        }, cancellationToken);
    }
}
