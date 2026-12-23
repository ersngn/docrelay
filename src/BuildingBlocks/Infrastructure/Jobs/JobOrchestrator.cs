using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>Per-cycle counts, for tests and telemetry (no identifiers, no payloads).</summary>
public sealed record JobCycleReport(int Claimed, int Succeeded, int Retried, int DeadLettered, int Reconciled, int Abandoned);

/// <summary>
/// Non-transactional worker orchestration (ADR-016 §5). It claims on the scheduler connection, then runs each
/// step as a short command through the full pipeline, each in a <b>new DI scope</b>: one authorized
/// <c>Enter()</c> and one unit of work per command. It never holds a tenant transaction across commands or across a provider call.
/// <list type="bullet">
/// <item>Eligible pointers are claimed <b>one at a time</b> and per lane, and a lease heartbeat runs while a pointer's commands
/// execute. A slow job therefore never burns the attempts of other tenants' pointers (security review M1).</item>
/// <item>Every pointer has its own exception boundary, so one failure never aborts the cycle (M2).</item>
/// <item>A job type with an external step (Amendment A2) runs Start → Prepare → provider call → Complete. The provider is called only
/// after Prepare returned from a verified commit of the attempt marker, at most once per marker; afterwards only the recording is
/// repeated, never the call.</item>
/// </list>
/// </summary>
public sealed partial class JobOrchestrator(IServiceScopeFactory scopes, DispatchQueueClient queue, RetryBackoffOptions backoff, JobRuntimeOptions options,
    JobTypeRegistry jobTypes, TimeProvider clock, ILogger<JobOrchestrator>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<JobOrchestrator>.Instance;

    /// <summary>Test seam: a step can be skipped to simulate a crash between the tenant commit and queue completion.</summary>
    internal Func<ClaimedPointer, bool>? SkipQueueCompletion { get; set; }

    /// <summary>One cycle of the default lane, and the finalization of exhausted jobs of every lane (it needs no provider).</summary>
    public async Task<JobCycleReport> RunOnceAsync(CancellationToken cancellationToken)
    {
        var outcomes = new List<JobStepOutcome>();

        // 1. Bounded exhausted claim: finalization only, never execution (ADR-016 §4.2).
        var exhausted = await queue.ClaimExhaustedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pointer in exhausted)
        {
            outcomes.Add((await GuardAsync(pointer, _ => FinalizeAsync(pointer, JobErrorCodes.AttemptsExhausted, cancellationToken), cancellationToken)
                .ConfigureAwait(false)).Outcome);
        }

        // 2. Eligible pointers, one claim at a time: Start → (external step) → Complete.
        var claimed = 0;
        while (claimed < options.MaxJobsPerCycle)
        {
            if (await RunNextAsync(JobLane.Default, cancellationToken).ConfigureAwait(false) is not { } step)
            {
                break;
            }

            claimed++;
            outcomes.Add(step.Outcome);
        }

        return new JobCycleReport(exhausted.Count + claimed,
            outcomes.Count(o => o == JobStepOutcome.Succeeded), outcomes.Count(o => o == JobStepOutcome.Retried), outcomes.Count(o => o == JobStepOutcome.Dead),
            outcomes.Count(o => o == JobStepOutcome.Reconciled), outcomes.Count(o => o == JobStepOutcome.Abandoned));
    }

    /// <summary>Claims and processes the next due pointer of one lane; null when none is due.</summary>
    public async Task<JobStepReport?> RunNextAsync(JobLane lane, CancellationToken cancellationToken)
    {
        var next = await queue.ClaimEligibleAsync(1, lane, cancellationToken).ConfigureAwait(false);
        return next.Count == 0
            ? null
            : await GuardAsync(next[0], lease => ExecuteAsync(next[0], lease, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Per-pointer exception boundary plus lease heartbeat (every lease / 3) while the pointer is processed. The heartbeat does not follow
    /// the host's stop token: an external step that has started is finished and recorded under a live lease (Amendment A2). It ends with
    /// the work and never replaces the work's result.
    /// </summary>
    private async Task<JobStepReport> GuardAsync(ClaimedPointer pointer, Func<PointerLease, Task<JobStepReport>> work, CancellationToken cancellationToken)
    {
        using var lease = new PointerLease(queue, pointer, options.Lease);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(pointer, lease, heartbeatStop.Token);
        try
        {
            return await work(lease).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // a poison job must not stop the worker; the lease expires and the pointer is retried
        catch (Exception)
#pragma warning restore CA1031
        {
            return Report(pointer, JobStepOutcome.Abandoned);
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    /// <summary>Renews until it is stopped or the lease is lost. A renewal that fails is tried again at the next interval; it never throws.</summary>
    private async Task HeartbeatAsync(ClaimedPointer pointer, PointerLease lease, CancellationToken stop)
    {
        var interval = TimeSpan.FromTicks(Math.Max(options.Lease.Ticks / 3, TimeSpan.FromMilliseconds(100).Ticks));
        while (true)
        {
            try
            {
                await Task.Delay(interval, stop).ConfigureAwait(false);
                if (!await lease.RenewAsync(stop).ConfigureAwait(false))
                {
                    return; // lease lost: the fenced recording will refuse a late result
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // the scheduler connection can fail for a moment; the work goes on and the next interval renews
            catch (Exception error)
#pragma warning restore CA1031
            {
                var errorType = error.GetType().Name;
                LogRenewalFailed(_logger, pointer.JobId, errorType);
            }
        }
    }

    private async Task<JobStepReport> FinalizeAsync(ClaimedPointer pointer, string code, CancellationToken cancellationToken)
    {
        Result<CompleteJobOutcome> outcome;
        try
        {
            outcome = await SendAsync(new FinalizeDeadJobCommand(pointer, code), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            var errorType = error.GetType().Name;
            LogFinalizationFailed(_logger, pointer.JobId, errorType); // claimed again after its lease; it must not stay unnoticed
            throw;
        }

        if (outcome is { IsSuccess: true, Value.DeadJobType: { } type } && jobTypes.DatabaseHandlerOf(type) is not null)
        {
            // A dead email is an ordinary outcome that its module records; a module's database-only job has nobody else to tell (N01: an
            // expiry that did not happen leaves an encrypted payload behind).
            LogDatabaseJobDead(_logger, pointer.JobId, type, code);
        }

        if (!outcome.IsSuccess || !await CompleteQueueAsync(pointer, outcome.Value.Status, cancellationToken).ConfigureAwait(false))
        {
            return Report(pointer, JobStepOutcome.Abandoned);
        }

        return Report(pointer, outcome.Value.Result == CompleteJobResult.AlreadyTerminal ? JobStepOutcome.Reconciled : JobStepOutcome.Dead);
    }

    private async Task<JobStepReport> ExecuteAsync(ClaimedPointer pointer, PointerLease lease, CancellationToken cancellationToken)
    {
        var start = await SendAsync(new StartJobCommand(pointer), cancellationToken).ConfigureAwait(false);
        if (!start.IsSuccess)
        {
            return Report(pointer, JobStepOutcome.Abandoned); // e.g. lease no longer held at authorization; it expires and is reclaimed
        }

        switch (start.Value.Result)
        {
            case StartJobResult.AlreadyTerminal:
                return await ReconcileAsync(pointer, start.Value.Status, cancellationToken).ConfigureAwait(false);
            case StartJobResult.Superseded or StartJobResult.LeaseLost:
                return Report(pointer, JobStepOutcome.Abandoned);
        }

        var jobType = start.Value.Descriptor!.JobType; // set for Started and AlreadyStarted
        if (jobTypes.LaneOf(jobType) is { } lane && lane != pointer.Lane)
        {
            // A pointer in another lane than its type's would bypass that lane's gate.
            return await FinalizeAsync(pointer, JobErrorCodes.ScopeMismatch, cancellationToken).ConfigureAwait(false);
        }

        if (jobTypes.ExternalHandlerOf(jobType) is { } external)
        {
            return await ExecuteExternalAsync(pointer, lease, external, cancellationToken).ConfigureAwait(false);
        }

        // DB-only job types complete with their effect in CompleteJob's own unit of work.
        Result<CompleteJobOutcome> completion;
        try
        {
            completion = await SendAsync(new CompleteJobCommand(pointer, JobCompletionKind.Succeeded), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // a poison job must not stop the worker; only a redacted code is recorded
        catch (Exception)
#pragma warning restore CA1031
        {
            completion = new Error(ErrorCodes.InternalError);
        }

        if (completion.IsSuccess)
        {
            if (completion.Value.Result is CompleteJobResult.Completed or CompleteJobResult.AlreadyTerminal
                && await CompleteQueueAsync(pointer, completion.Value.Status, cancellationToken).ConfigureAwait(false))
            {
                return Report(pointer, completion.Value.Result == CompleteJobResult.Completed ? JobStepOutcome.Succeeded : JobStepOutcome.Reconciled);
            }

            return Report(pointer, JobStepOutcome.Abandoned);
        }

        // Failure: retry with backoff while attempts remain, otherwise dead-letter (both fenced).
        if (!pointer.IsLastAttempt)
        {
            var recorded = await SendAsync(new CompleteJobCommand(pointer, JobCompletionKind.RetryScheduled, JobErrorCodes.HandlerFailed), cancellationToken)
                .ConfigureAwait(false);
            return Report(pointer, recorded.IsSuccess && recorded.Value.Result == CompleteJobResult.Completed
                && await queue.RetryAsync(pointer, RetryDelay(jobType, pointer.Attempt), cancellationToken).ConfigureAwait(false)
                ? JobStepOutcome.Retried
                : JobStepOutcome.Abandoned);
        }

        return await FinalizeAsync(pointer, JobErrorCodes.HandlerFailed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The external step (Amendment A2; design N01 §4.5). The host's stop token is honoured only here, before Prepare: once a marker
    /// may be committed, the provider is called and the result is recorded, each under its own time limit.
    /// </summary>
    private async Task<JobStepReport> ExecuteExternalAsync(ClaimedPointer pointer, PointerLease lease, ModuleJobHandlerRegistration external, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Result<PrepareExternalStepOutcome> prepared;
        try
        {
            prepared = await SendAsync(new PrepareExternalStepCommand(pointer), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Prepare failed, or its commit is unknown: this process knows it never called the provider, a definite result
        catch (Exception error)
#pragma warning restore CA1031
        {
            var errorType = error.GetType().Name;
            LogPrepareFailed(_logger, pointer.JobId, pointer.Attempt, errorType);
            return await RecordAsync(pointer, lease, external.Type.Name, ExternalStepResult.NotAccepted(JobErrorCodes.HandlerFailed), provided: null).ConfigureAwait(false);
        }

        if (!prepared.IsSuccess)
        {
            return Report(pointer, JobStepOutcome.Abandoned); // the lease was lost: nothing was committed and nothing is sent
        }

        switch (prepared.Value)
        {
            case { Status: PrepareExternalStepStatus.Ready, Input: { } input }:
                var provided = await CallProviderAsync(pointer, external, input).ConfigureAwait(false);
                return await RecordAsync(pointer, lease, external.Type.Name, provided, provided).ConfigureAwait(false);
            case { Status: PrepareExternalStepStatus.Ended, Result: { } ended }:
                return await RecordAsync(pointer, lease, external.Type.Name, ended, provided: null).ConfigureAwait(false);
            case { Status: PrepareExternalStepStatus.CannotRun }:
                return await FinalizeAsync(pointer, JobErrorCodes.ScopeMismatch, CancellationToken.None).ConfigureAwait(false);
            case { Status: PrepareExternalStepStatus.AlreadyTerminal, JobStatus: var status }:
                return await ReconcileAsync(pointer, status, CancellationToken.None).ConfigureAwait(false);
            default:
                return Report(pointer, JobStepOutcome.Abandoned); // superseded by a newer attempt
        }
    }

    /// <summary>
    /// One provider call, outside every transaction, under the type's own time limit. An executor that ignores the limit does not hold the
    /// lane: after <see cref="JobRuntimeOptions.ExecutionGrace"/> the runtime stops waiting and the outcome is
    /// <see cref="ExternalStepResult.Unknown"/>. The call itself cannot be taken back: it is still the only one for this job, it may still
    /// reach the provider, and it keeps its input in memory until it ends.
    /// </summary>
    private async Task<ExternalStepResult> CallProviderAsync(ClaimedPointer pointer, ModuleJobHandlerRegistration external, ExternalStepInput input)
    {
        var limit = external.Type.ExecutionBudget!.Value; // set for every type with an external step
        var answer = new TaskCompletionSource<ExternalStepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = Task.Run(() => ExecuteOnceAsync(pointer, external, input, limit, answer), CancellationToken.None);
        try
        {
            var result = await answer.Task.WaitAsync(limit + options.ExecutionGrace, clock).ConfigureAwait(false);
            _ = ObserveEndAsync(pointer, call);
            return result;
        }
        catch (TimeoutException)
        {
            LogExecutorOverdue(_logger, pointer.JobId, pointer.Attempt);
            _ = ObserveLateAsync(pointer, answer.Task, call);
            return ExternalStepResult.Unknown;
        }
    }

    /// <summary>Always gives an answer, and gives it before the executor's scope is disposed: disposal can neither change nor delay it. An
    /// executor that cannot be created never called the provider, a definite result that every job would get now; any later exception, or
    /// no result, is unknown.</summary>
    private async Task ExecuteOnceAsync(ClaimedPointer pointer, ModuleJobHandlerRegistration external, ExternalStepInput input, TimeSpan limit,
        TaskCompletionSource<ExternalStepResult> answer)
    {
        var neverCalled = ExternalStepResult.NotAccepted(JobErrorCodes.HandlerFailed, providerUnavailable: true);
        IJobExecutor? executor = null;
        try
        {
            using var budget = new CancellationTokenSource(limit, clock);
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var result = neverCalled;
                try
                {
                    executor = (IJobExecutor)scope.ServiceProvider.GetRequiredService(external.ExecutorType!); // checked at start-up
                    result = ExternalStepResult.Unknown; // from here on the provider may have been called
                    result = await executor.ExecuteAsync(input, budget.Token).ConfigureAwait(false) ?? ExternalStepResult.Unknown;
                }
#pragma warning disable CA1031 // only the exception type is logged; the result says what is known
                catch (Exception error)
#pragma warning restore CA1031
                {
                    LogCallFailed(pointer, error, executor is not null);
                }
                finally
                {
                    answer.TrySetResult(result);
                }
            }
        }
#pragma warning disable CA1031 // the scope could not be created, or disposing it failed; an answer given before is not changed
        catch (Exception error)
#pragma warning restore CA1031
        {
            answer.TrySetResult(executor is null ? neverCalled : ExternalStepResult.Unknown);
            LogCallFailed(pointer, error, executor is not null);
        }
    }

    private void LogCallFailed(ClaimedPointer pointer, Exception error, bool called)
    {
        var errorType = error.GetType().Name;
        if (called)
        {
            LogExecutorFailed(_logger, pointer.JobId, pointer.Attempt, errorType);
        }
        else
        {
            LogExecutorNotCreated(_logger, pointer.JobId, pointer.Attempt, errorType);
        }
    }

    /// <summary>After the answer: the executor's scope should end soon. One that does not keeps its input and its connections, so it is an
    /// Error event; the job itself is not affected.</summary>
    private async Task ObserveEndAsync(ClaimedPointer pointer, Task call)
    {
        try
        {
            await call.WaitAsync(options.ExecutionGrace, clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogScopeStuck(_logger, pointer.JobId, pointer.Attempt);
        }
    }

    private async Task ObserveLateAsync(ClaimedPointer pointer, Task<ExternalStepResult> answer, Task call)
    {
        var late = await answer.ConfigureAwait(false);
        LogLateResult(_logger, pointer.JobId, pointer.Attempt, late.Kind);
        await ObserveEndAsync(pointer, call).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the result, up to <see cref="JobRuntimeOptions.RecordingRetryDelays"/> more times: <b>only the recording</b>, never the step.
    /// A repeat after a commit whose answer was lost finds the job final or superseded. Once the recording is confirmed, only the queue
    /// update is repeated. The effective result decides the queue action.
    /// <para>A result with a minimum retry delay first holds the pointer for that delay and is recorded only then (N01-R1). So once it is
    /// recorded, nothing claims the job early and uses an attempt, whatever happens to the commit's answer, the queue update or this
    /// process. If the hold cannot be confirmed, nothing is recorded: the same as a Worker that ended before recording.</para>
    /// </summary>
    private async Task<JobStepReport> RecordAsync(ClaimedPointer pointer, PointerLease lease, string jobType, ExternalStepResult result, ExternalStepResult? provided)
    {
        CompleteJobOutcome? recorded = null;
        var held = result.MinimumRetryDelay == TimeSpan.Zero || pointer.IsLastAttempt; // nothing to hold: no delay, or no next attempt
        for (var attempt = 0; ; attempt++)
        {
            var failure = "";
            try
            {
                held = held || await lease.HoldAsync(result.MinimumRetryDelay, CancellationToken.None).ConfigureAwait(false);
                if (!held)
                {
                    failure = "lease_lost";
                }
                else if (recorded is null)
                {
                    var completion = await SendAsync(CompleteJobCommand.Record(pointer, result), CancellationToken.None).ConfigureAwait(false);
                    if (completion.IsSuccess)
                    {
                        recorded = completion.Value;
                        if (result.Kind == ExternalStepResultKind.Accepted && recorded.Status != JobStatus.Succeeded)
                        {
                            LogAcceptedDropped(_logger, pointer.JobId, pointer.Attempt, recorded.Result, recorded.Status);
                        }
                    }
                    else
                    {
                        failure = completion.Error.Code; // for example the lease is not held any more
                    }
                }

                if (recorded is not null)
                {
                    return new JobStepReport(pointer.JobId, await FollowAsync(pointer, jobType, recorded).ConfigureAwait(false), provided);
                }
            }
#pragma warning disable CA1031 // the database can fail for a moment; the result must not be lost, and the step is never repeated
            catch (Exception error)
#pragma warning restore CA1031
            {
                failure = error.GetType().Name;
            }

            if (attempt >= options.RecordingRetryDelays.Count)
            {
                if (recorded is null)
                {
                    LogRecordingFailed(_logger, pointer.JobId, pointer.Attempt, result.Kind, failure);
                }
                else
                {
                    LogQueueUpdateFailed(_logger, pointer.JobId, pointer.Attempt, recorded.Status, failure);
                }

                return new JobStepReport(pointer.JobId, JobStepOutcome.Abandoned, provided);
            }

            await Task.Delay(options.RecordingRetryDelays[attempt], clock).ConfigureAwait(false);
        }
    }

    /// <summary>The queue action that the recorded state requires.</summary>
    private async Task<JobStepOutcome> FollowAsync(ClaimedPointer pointer, string jobType, CompleteJobOutcome recorded)
    {
        if (recorded.Result is CompleteJobResult.Completed && recorded is { Status: JobStatus.Failed, Recorded: { } effective })
        {
            var delay = RetryDelay(jobType, pointer.Attempt);
            return await queue.RetryAsync(pointer, delay > effective.MinimumRetryDelay ? delay : effective.MinimumRetryDelay, CancellationToken.None).ConfigureAwait(false)
                ? JobStepOutcome.Retried
                : JobStepOutcome.Abandoned;
        }

        if (recorded.Result is not (CompleteJobResult.Completed or CompleteJobResult.AlreadyTerminal)
            || !await CompleteQueueAsync(pointer, recorded.Status, CancellationToken.None).ConfigureAwait(false))
        {
            return JobStepOutcome.Abandoned;
        }

        return (recorded.Result, recorded.Status) switch
        {
            (CompleteJobResult.AlreadyTerminal, _) => JobStepOutcome.Reconciled,
            (_, JobStatus.Succeeded) => JobStepOutcome.Succeeded,
            _ => JobStepOutcome.Dead,
        };
    }

    private async Task<JobStepReport> ReconcileAsync(ClaimedPointer pointer, JobStatus status, CancellationToken cancellationToken) =>
        Report(pointer, await CompleteQueueAsync(pointer, status, cancellationToken).ConfigureAwait(false) ? JobStepOutcome.Reconciled : JobStepOutcome.Abandoned);

    private static JobStepReport Report(ClaimedPointer pointer, JobStepOutcome outcome) => new(pointer.JobId, outcome, ProviderResult: null);

    /// <summary>The type's declared backoff, or the runtime's default (ADR-016 §4.5, Amendment A2).</summary>
    private TimeSpan RetryDelay(string jobType, int attempt)
    {
        var declared = jobTypes.Find(jobType) is { RetryBase: { } retryBase, RetryCap: { } retryCap } ? new RetryBackoffOptions { Base = retryBase, Cap = retryCap } : backoff;
        return declared.Delay(attempt, Random.Shared.NextDouble());
    }

    private async Task<bool> CompleteQueueAsync(ClaimedPointer pointer, JobStatus status, CancellationToken cancellationToken)
    {
        if (SkipQueueCompletion?.Invoke(pointer) == true || !JobStatuses.IsTerminal(status))
        {
            return false;
        }

        return await queue.CompleteAsync(pointer, status, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(command, cancellationToken).ConfigureAwait(false);
        }
    }

    // Identifiers, attempts, stable codes and exception type names only (ADR-016 §4.7): no exception text, payload, address or token.

    [LoggerMessage(EventId = 46001, Level = LogLevel.Error, Message = "Job {JobId} could not be finalized ({ErrorType}); it is claimed again after its lease")]
    private static partial void LogFinalizationFailed(ILogger logger, Guid jobId, string errorType);

    [LoggerMessage(EventId = 46002, Level = LogLevel.Warning, Message = "Job {JobId}: preparing attempt {Attempt} failed ({ErrorType}); the provider was not called")]
    private static partial void LogPrepareFailed(ILogger logger, Guid jobId, int attempt, string errorType);

    [LoggerMessage(EventId = 46003, Level = LogLevel.Warning, Message = "Job {JobId}: the provider call of attempt {Attempt} failed unexpectedly ({ErrorType}); its outcome is unknown unless it had already answered")]
    private static partial void LogExecutorFailed(ILogger logger, Guid jobId, int attempt, string errorType);

    [LoggerMessage(EventId = 46004, Level = LogLevel.Error, Message = "Job {JobId}: the result of attempt {Attempt} ({Result}) could not be recorded ({Failure}); the step is not repeated, and an open attempt marker makes its outcome unknown")]
    private static partial void LogRecordingFailed(ILogger logger, Guid jobId, int attempt, ExternalStepResultKind result, string failure);

    [LoggerMessage(EventId = 46005, Level = LogLevel.Warning, Message = "Job {JobId}: the provider accepted attempt {Attempt}, but the job is {Result} ({Status}); the late result was dropped and nothing is sent again")]
    private static partial void LogAcceptedDropped(ILogger logger, Guid jobId, int attempt, CompleteJobResult result, JobStatus status);

    [LoggerMessage(EventId = 46010, Level = LogLevel.Error, Message = "Job {JobId}: the executor of attempt {Attempt} could not be created ({ErrorType}); the provider was not called")]
    private static partial void LogExecutorNotCreated(ILogger logger, Guid jobId, int attempt, string errorType);

    [LoggerMessage(EventId = 46012, Level = LogLevel.Error, Message = "Job {JobId} of type {JobType} ended dead ({Code}); its effect did not happen and is not tried again")]
    private static partial void LogDatabaseJobDead(ILogger logger, Guid jobId, string jobType, string code);

    [LoggerMessage(EventId = 46011, Level = LogLevel.Error, Message = "Job {JobId}: attempt {Attempt} has its result, but the executor's scope does not end; it keeps its input and connections until the Worker restarts")]
    private static partial void LogScopeStuck(ILogger logger, Guid jobId, int attempt);

    [LoggerMessage(EventId = 46007, Level = LogLevel.Error, Message = "Job {JobId}: the provider call of attempt {Attempt} ignored its time limit; it is no longer waited for, its outcome is unknown and it is not repeated")]
    private static partial void LogExecutorOverdue(ILogger logger, Guid jobId, int attempt);

    [LoggerMessage(EventId = 46008, Level = LogLevel.Warning, Message = "Job {JobId}: the overdue provider call of attempt {Attempt} ended ({Result}); its late result changes nothing")]
    private static partial void LogLateResult(ILogger logger, Guid jobId, int attempt, ExternalStepResultKind result);

    [LoggerMessage(EventId = 46009, Level = LogLevel.Warning, Message = "Job {JobId}: attempt {Attempt} is recorded ({Status}), but its queue entry could not be updated ({Failure}); it is claimed again after its lease or minimum retry delay")]
    private static partial void LogQueueUpdateFailed(ILogger logger, Guid jobId, int attempt, JobStatus status, string failure);

    [LoggerMessage(EventId = 46006, Level = LogLevel.Warning, Message = "Job {JobId}: a lease renewal failed ({ErrorType}); it is tried again at the next interval")]
    private static partial void LogRenewalFailed(ILogger logger, Guid jobId, string errorType);
}

public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Outbox, job scheduler, messaging context and the registries (API and Worker). Idempotency stays on the fail-closed store
    /// unless <paramref name="durableIdempotency"/> is set (ADR-014 A3 production switch).
    /// </summary>
    public static IServiceCollection AddDocRelayMessaging(this IServiceCollection services, IConfiguration configuration, bool durableIdempotency)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<MessagingDbContext>(MessagingDbContext.SchemaName);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new JobRuntimeOptions());
        services.TryAddSingleton(new DurableIdempotencyOptions());
        services.TryAddSingleton(sp => new IntegrationEventRegistry(
            sp.GetServices<EventRegistration>(), sp.GetServices<ConsumerRegistration>()));
        services.TryAddSingleton(sp => new JobTypeRegistry(
            sp.GetServices<ModuleJobTypeRegistration>(), sp.GetServices<ModuleJobHandlerRegistration>(), sp.GetServices<JobLaneGateRegistration>()));
        services.TryAddScoped<IOutbox, Outbox>();
        services.TryAddScoped<IJobScheduler, JobScheduler>();
        services.TryAddScoped<PostgresIdempotencyStore>();
        if (durableIdempotency)
        {
            services.Replace(ServiceDescriptor.Scoped<IIdempotencyStore>(sp => sp.GetRequiredService<PostgresIdempotencyStore>()));
        }

        return services;
    }
}

public static class JobRuntimeServiceCollectionExtensions
{
    public const string SchedulerConnectionStringName = "DocRelayScheduler";

    /// <summary>
    /// The worker job runtime (Worker host only): scheduler data source, queue client, lease verifier, the four
    /// fenced job commands with their authorizer, built-in job types, the orchestrator, and the System actor for
    /// every worker scope. The API host must never call this.
    /// </summary>
    public static IServiceCollection AddDocRelayJobRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(_ => SchedulerDataSource.Create(
            configuration.GetConnectionString(SchedulerConnectionStringName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{SchedulerConnectionStringName} is not configured.")));
        services.TryAddSingleton(new RetryBackoffOptions());
        services.TryAddSingleton<DispatchQueueClient>();
        services.TryAddSingleton<ILeaseVerifier>(sp => sp.GetRequiredService<DispatchQueueClient>());
        services.TryAddSingleton<JobOrchestrator>();
        services.Replace(ServiceDescriptor.Scoped<ICurrentActor>(_ => new WorkerSystemActor()));

        services.AddScoped<IJobTypeHandler, OutboxPublishJob>();
        services.AddScoped<IJobTypeHandler, EventDeliveryJob>();
        services.AddCommandHandler<StartJobCommand, StartJobOutcome, StartJobHandler>();
        services.AddCommandHandler<PrepareExternalStepCommand, PrepareExternalStepOutcome, PrepareExternalStepHandler>();
        services.AddCommandHandler<CompleteJobCommand, CompleteJobOutcome, CompleteJobHandler>();
        services.AddCommandHandler<FinalizeDeadJobCommand, CompleteJobOutcome, FinalizeDeadJobHandler>();
        services.AddRequestAuthorizer<StartJobCommand, WorkerJobAuthorizer>();
        services.AddRequestAuthorizer<PrepareExternalStepCommand, WorkerJobAuthorizer>();
        services.AddRequestAuthorizer<CompleteJobCommand, WorkerJobAuthorizer>();
        services.AddRequestAuthorizer<FinalizeDeadJobCommand, WorkerJobAuthorizer>();
        services.AddConsumerCatchUpRuntime(); // ADR-016 Amendment A1 (U01): Worker-only, like the rest of the job runtime
        return services;
    }
}
