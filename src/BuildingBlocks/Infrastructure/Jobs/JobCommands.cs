using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The internal worker actor (ADR-016 §5). Constructed only by <see cref="JobRuntimeServiceCollectionExtensions.AddDocRelayJobRuntime"/>,
/// which only the Worker host calls. The API host never registers it.
/// </summary>
public sealed class WorkerSystemActor : ICurrentActor
{
    public const string SubjectPrefix = "worker:";

    internal WorkerSystemActor()
    {
    }

    public bool IsAuthenticated => true;

    public ActorAudience Audience => ActorAudience.System;

    public string? SubjectId => SubjectPrefix + "job-runtime";
}

/// <summary>
/// Authorizes the three job commands (ADR-016 §5): the System worker actor and a live lease on exactly this
/// pointer, hint, job and token. Only then is the database-verified hint entered as the workspace scope.
/// </summary>
public sealed class WorkerJobAuthorizer(ILeaseVerifier leases)
    : IRequestAuthorizer<StartJobCommand>, IRequestAuthorizer<CompleteJobCommand>, IRequestAuthorizer<FinalizeDeadJobCommand>
{
    public Task<AuthorizationDecision> AuthorizeAsync(StartJobCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.Pointer, actor, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(CompleteJobCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.Pointer, actor, cancellationToken);

    public Task<AuthorizationDecision> AuthorizeAsync(FinalizeDeadJobCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        DecideAsync(request?.Pointer, actor, cancellationToken);

    private async Task<AuthorizationDecision> DecideAsync(ClaimedPointer? pointer, ICurrentActor actor, CancellationToken cancellationToken)
    {
        if (pointer is null || actor is not WorkerSystemActor || actor.Audience != ActorAudience.System)
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        return await leases.IsHeldAsync(pointer, cancellationToken).ConfigureAwait(false)
            ? AuthorizationDecision.AllowWorkspace(pointer.WorkspaceHintId)
            : AuthorizationDecision.Deny(Error.NotFound);
    }
}

/// <summary>A job type's DB-only completion effect, run inside <c>CompleteJob</c>'s unit of work.</summary>
public interface IJobTypeHandler
{
    string JobType { get; }

    ExternalOutcomePolicy ExternalOutcomePolicy { get; }

    Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken);
}

internal sealed record LockedJob(string Status, int AttemptFence, string JobType, Guid ResourceId, string IdempotencyKey);

internal static class JobRows
{
    /// <summary>Takes the job row lock (ADR-016 §4.6); RLS limits it to the entered scope.</summary>
    public static async Task<LockedJob?> LockAsync(MessagingDbContext messaging, Guid jobId, CancellationToken cancellationToken) =>
        (await messaging.Database.SqlQuery<LockedJob>($"""
            SELECT status AS "Status", attempt_fence AS "AttemptFence", job_type AS "JobType",
                   resource_id AS "ResourceId", idempotency_key AS "IdempotencyKey"
            FROM messaging.jobs WHERE id = {jobId} FOR UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>
    /// Sets the job's state under its row lock. The fence never goes back (<c>GREATEST</c>), and the version always
    /// advances; both are computed by the database from the row, not from a value read earlier.
    /// </summary>
    public static Task<int> SetAsync(MessagingDbContext messaging, Guid jobId, string status, int attemptFence, string? errorCode, CancellationToken cancellationToken)
    {
        // NEVER MERGE: planted defects.
        if (DocRelay.BuildingBlocks.Infrastructure.Persistence.Mutation.Is("fence-set-to-attempt"))
        {
            return messaging.Jobs.Where(job => job.Id == jobId).ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, status).SetProperty(job => job.AttemptFence, attemptFence)
                .SetProperty(job => job.LastErrorCode, errorCode).SetProperty(job => job.Version, job => job.Version + 1), cancellationToken);
        }

        if (DocRelay.BuildingBlocks.Infrastructure.Persistence.Mutation.Is("version-not-advanced"))
        {
            return messaging.Jobs.Where(job => job.Id == jobId).ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, status).SetProperty(job => job.AttemptFence, job => Math.Max(job.AttemptFence, attemptFence))
                .SetProperty(job => job.LastErrorCode, errorCode), cancellationToken);
        }

        if (DocRelay.BuildingBlocks.Infrastructure.Persistence.Mutation.Is("job-ungranted-column"))
        {
            return messaging.Jobs.Where(job => job.Id == jobId).ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, status).SetProperty(job => job.AttemptFence, job => Math.Max(job.AttemptFence, attemptFence))
                .SetProperty(job => job.LastErrorCode, errorCode).SetProperty(job => job.Version, job => job.Version + 1)
                .SetProperty(job => job.Payload, "{}"), cancellationToken);
        }

        if (DocRelay.BuildingBlocks.Infrastructure.Persistence.Mutation.Is("job-tenant-filter-ignored"))
        {
            return messaging.Jobs.IgnoreQueryFilters().Where(job => job.Id == jobId).ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, status).SetProperty(job => job.AttemptFence, job => Math.Max(job.AttemptFence, attemptFence))
                .SetProperty(job => job.LastErrorCode, errorCode).SetProperty(job => job.Version, job => job.Version + 1), cancellationToken);
        }

        return SetCoreAsync(messaging, jobId, status, attemptFence, errorCode, cancellationToken);
    }

    private static Task<int> SetCoreAsync(MessagingDbContext messaging, Guid jobId, string status, int attemptFence, string? errorCode, CancellationToken cancellationToken) =>
        messaging.Jobs
            .Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.Status, status)
                .SetProperty(job => job.AttemptFence, job => Math.Max(job.AttemptFence, attemptFence))
                .SetProperty(job => job.LastErrorCode, errorCode)
                .SetProperty(job => job.Version, job => job.Version + 1), cancellationToken);
}

/// <summary>ADR-016 §4 "StartJob": fence the attempt under the job row lock, or report why not.</summary>
public sealed class StartJobHandler(MessagingDbContext messaging, ILeaseVerifier leases) : ICommandHandler<StartJobCommand, StartJobOutcome>
{
    public Task<Result<StartJobOutcome>> HandleAsync(StartJobCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var pointer = command.Pointer;
        return messaging.ExecuteInTenantTransactionAsync<Result<StartJobOutcome>>(async ct =>
        {
            var job = await JobRows.LockAsync(messaging, pointer.JobId, ct).ConfigureAwait(false);
            if (job is null)
            {
                return Error.NotFound; // unreachable with the composite FK; finalized as scope_mismatch
            }

            var status = JobStatuses.FromWire(job.Status);
            var descriptor = new JobDescriptor(pointer.JobId, job.JobType, job.ResourceId, job.IdempotencyKey);
            if (JobStatuses.IsTerminal(status))
            {
                return new StartJobOutcome(StartJobResult.AlreadyTerminal, status, null);
            }

            if (job.AttemptFence > pointer.Attempt)
            {
                return new StartJobOutcome(StartJobResult.Superseded, status, null);
            }

            if (job.AttemptFence == pointer.Attempt)
            {
                // Same claim repeated: still running → AlreadyStarted; already concluded as a retry → Superseded (L4).
                return status == JobStatus.Running
                    ? new StartJobOutcome(StartJobResult.AlreadyStarted, status, descriptor)
                    : new StartJobOutcome(StartJobResult.Superseded, status, null);
            }

            if (!await leases.IsHeldAsync(pointer, ct).ConfigureAwait(false))
            {
                return new StartJobOutcome(StartJobResult.LeaseLost, status, null);
            }

            await JobRows.SetAsync(messaging, pointer.JobId, "running", pointer.Attempt, null, ct).ConfigureAwait(false);
            return new StartJobOutcome(StartJobResult.Started, JobStatus.Running, descriptor);
        }, cancellationToken);
    }
}

/// <summary>
/// ADR-016 §4.6 "CompleteJob": job row lock + attempt fence, DB effect, lease re-verification <b>under the lock</b>,
/// terminal state. A lost lease returns a failure, so the unit of work rolls the effect back.
/// </summary>
public sealed class CompleteJobHandler(MessagingDbContext messaging, ILeaseVerifier leases, IEnumerable<IJobTypeHandler> jobTypes)
    : ICommandHandler<CompleteJobCommand, CompleteJobOutcome>
{
    public Task<Result<CompleteJobOutcome>> HandleAsync(CompleteJobCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var pointer = command.Pointer;
        return messaging.ExecuteInTenantTransactionAsync<Result<CompleteJobOutcome>>(async ct =>
        {
            var job = await JobRows.LockAsync(messaging, pointer.JobId, ct).ConfigureAwait(false);
            if (job is null)
            {
                return Error.NotFound;
            }

            var status = JobStatuses.FromWire(job.Status);
            if (JobStatuses.IsTerminal(status))
            {
                return new CompleteJobOutcome(CompleteJobResult.AlreadyTerminal, status);
            }

            if (status != JobStatus.Running || job.AttemptFence != pointer.Attempt)
            {
                return new CompleteJobOutcome(CompleteJobResult.Superseded, status);
            }

            if (command.Kind == JobCompletionKind.Succeeded)
            {
                var handler = jobTypes.SingleOrDefault(t => string.Equals(t.JobType, job.JobType, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException("No handler is registered for this job type.");
                var row = await messaging.Jobs.AsNoTracking().SingleAsync(j => j.Id == pointer.JobId, ct).ConfigureAwait(false);
                var effect = await handler.ApplyAsync(row, ct).ConfigureAwait(false);
                if (!effect.IsSuccess)
                {
                    return effect.Error; // rolls back the effect and any inbox row
                }
            }

            // Re-verify the lease while holding the job row lock, after the effect (ADR-016 §4.6 step 3).
            if (!await leases.IsHeldAsync(pointer, ct).ConfigureAwait(false))
            {
                return new Error(ErrorCodes.StateConflict); // LeaseLost: roll back everything
            }

            var next = command.Kind == JobCompletionKind.Succeeded ? "succeeded" : "failed";
            var code = command.Kind == JobCompletionKind.Succeeded ? null : RedactedCode(command.ErrorCode);
            await JobRows.SetAsync(messaging, pointer.JobId, next, pointer.Attempt, code, ct).ConfigureAwait(false);
            return new CompleteJobOutcome(CompleteJobResult.Completed, JobStatuses.FromWire(next));
        }, cancellationToken);
    }

    internal static string RedactedCode(string? code) =>
        code is not null && JobErrorCodes.All.Contains(code) ? code : JobErrorCodes.HandlerFailed;
}

/// <summary>ADR-016 §4.7: fenced dead-letter finalization, including attempts that never reached StartJob.</summary>
public sealed class FinalizeDeadJobHandler(MessagingDbContext messaging, ILeaseVerifier leases)
    : ICommandHandler<FinalizeDeadJobCommand, CompleteJobOutcome>
{
    public Task<Result<CompleteJobOutcome>> HandleAsync(FinalizeDeadJobCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var pointer = command.Pointer;
        return messaging.ExecuteInTenantTransactionAsync<Result<CompleteJobOutcome>>(async ct =>
        {
            var job = await JobRows.LockAsync(messaging, pointer.JobId, ct).ConfigureAwait(false);
            if (job is null)
            {
                return Error.NotFound;
            }

            var status = JobStatuses.FromWire(job.Status);
            if (JobStatuses.IsTerminal(status))
            {
                return new CompleteJobOutcome(CompleteJobResult.AlreadyTerminal, status);
            }

            if (job.AttemptFence > pointer.Attempt)
            {
                return new CompleteJobOutcome(CompleteJobResult.Superseded, status);
            }

            if (!await leases.IsHeldAsync(pointer, ct).ConfigureAwait(false))
            {
                return new Error(ErrorCodes.StateConflict); // stale finalizer: roll back
            }

            await JobRows.SetAsync(messaging, pointer.JobId, "dead", pointer.Attempt, CompleteJobHandler.RedactedCode(command.ErrorCode), ct)
                .ConfigureAwait(false);
            return new CompleteJobOutcome(CompleteJobResult.Completed, JobStatus.Dead);
        }, cancellationToken);
    }
}

/// <summary>
/// <see cref="MessagingJobTypes.OutboxPublish"/>: one delivery job (+ pointer) per registered consumer, then the
/// outbox row is marked published. Re-running after a crash is safe: delivery jobs are keyed by
/// <c>deliver:{outbox}:{consumer}</c> (UNIQUE(workspace_id, idempotency_key)).
/// </summary>
public sealed class OutboxPublishJob(MessagingDbContext messaging, IntegrationEventRegistry registry, IWorkspaceScope scope,
    JobRuntimeOptions options, TimeProvider clock) : IJobTypeHandler
{
    public string JobType => MessagingJobTypes.OutboxPublish;

    public ExternalOutcomePolicy ExternalOutcomePolicy => ExternalOutcomePolicy.None;

    public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var workspaceId = scope.WorkspaceId ?? throw new InvalidOperationException("No workspace scope.");
        var message = await messaging.Outbox.SingleOrDefaultAsync(m => m.Id == job.ResourceId, cancellationToken).ConfigureAwait(false);
        if (message is null)
        {
            return new Error(ErrorCodes.DomainValidationFailed);
        }

        var now = clock.GetUtcNow();
        foreach (var consumer in registry.ConsumersOf(message.EventType))
        {
            var key = $"deliver:{message.Id:N}:{consumer.Consumer}";
            if (await messaging.Jobs.AnyAsync(j => j.IdempotencyKey == key, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var deliveryId = Guid.CreateVersion7(now);
            messaging.Jobs.Add(Outbox.NewJob(deliveryId, workspaceId, MessagingJobTypes.EventDeliver, message.Id, key,
                System.Text.Json.JsonSerializer.Serialize(new { consumer = consumer.Consumer }), now));
            await messaging.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await Outbox.EnqueuePointerAsync(messaging, workspaceId, deliveryId, options.MaxAttempts, now, cancellationToken).ConfigureAwait(false);
        }

        message.Status = "published";
        message.PublishedAt = now;
        await messaging.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}

/// <summary>
/// <see cref="MessagingJobTypes.EventDeliver"/>: inbox row + consumer effect in one transaction. A duplicate
/// delivery finds the inbox row and produces no second business effect (F04 criterion 2).
/// </summary>
public sealed class EventDeliveryJob(MessagingDbContext messaging, IntegrationEventRegistry registry, IWorkspaceScope scope, IServiceProvider services)
    : IJobTypeHandler
{
    public string JobType => MessagingJobTypes.EventDeliver;

    public ExternalOutcomePolicy ExternalOutcomePolicy => ExternalOutcomePolicy.None;

    public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var workspaceId = scope.WorkspaceId ?? throw new InvalidOperationException("No workspace scope.");
        string? consumerName;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(job.Payload);
            consumerName = document.RootElement.TryGetProperty("consumer", out var value) ? value.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            consumerName = null;
        }

        var message = await messaging.Outbox.AsNoTracking().SingleOrDefaultAsync(m => m.Id == job.ResourceId, cancellationToken).ConfigureAwait(false);
        var consumer = message is null || consumerName is null ? null : registry.Consumer(message.EventType, consumerName);
        if (message is null || consumer is null)
        {
            return new Error(ErrorCodes.DomainValidationFailed);
        }

        var inboxId = Guid.CreateVersion7();
        var inserted = await messaging.Database.ExecuteSqlAsync($"""
            INSERT INTO messaging.inbox_messages (id, workspace_id, consumer, message_id)
            VALUES ({inboxId}, {workspaceId}, {consumer.Consumer}, {message.Id})
            ON CONFLICT (workspace_id, consumer, message_id) DO NOTHING
            """, cancellationToken).ConfigureAwait(false);
        if (inserted == 0)
        {
            return true; // already processed: no second effect
        }

        var context = new IntegrationEventContext(message.Id, message.EventType, message.SchemaVersion, workspaceId,
            new IntegrationEventMetadata(message.AggregateId, message.AggregateVersion, message.CorrelationId), message.CreatedAt);
        return await consumer.Invoke(services, context, message.Payload, cancellationToken).ConfigureAwait(false);
    }
}
