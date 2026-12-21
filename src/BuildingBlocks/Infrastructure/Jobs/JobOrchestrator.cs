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

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>Per-cycle counts, for tests and telemetry (no identifiers, no payloads).</summary>
public sealed record JobCycleReport(int Claimed, int Succeeded, int Retried, int DeadLettered, int Reconciled, int Abandoned);

/// <summary>
/// Non-transactional worker orchestration (ADR-016 §5). It claims on the scheduler connection, then runs each
/// step as a short command through the full pipeline, each in a <b>new DI scope</b>: one authorized
/// <c>Enter()</c> and one unit of work per command. It never holds a tenant transaction across commands. External
/// provider calls would run here, between Start and Complete; none exist in F04, which ships only DB-only job types.
/// <list type="bullet">
/// <item>Eligible pointers are claimed <b>one at a time</b>, and a lease heartbeat runs while a pointer's commands
/// execute. A slow job therefore never burns the attempts of other tenants' pointers (security review M1).</item>
/// <item>Every pointer has its own exception boundary, so one failure never aborts the cycle (M2).</item>
/// </list>
/// </summary>
public sealed class JobOrchestrator(IServiceScopeFactory scopes, DispatchQueueClient queue, RetryBackoffOptions backoff, JobRuntimeOptions options)
{
    private enum Outcome { Succeeded, Retried, Dead, Reconciled, Abandoned }

    /// <summary>Test seam: a step can be skipped to simulate a crash between the tenant commit and queue completion.</summary>
    internal Func<ClaimedPointer, bool>? SkipQueueCompletion { get; set; }

    public async Task<JobCycleReport> RunOnceAsync(CancellationToken cancellationToken)
    {
        var outcomes = new List<Outcome>();

        // 1. Bounded exhausted claim: finalization only, never execution (ADR-016 §4.2).
        var exhausted = await queue.ClaimExhaustedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pointer in exhausted)
        {
            outcomes.Add(await GuardAsync(pointer, () => FinalizeAsync(pointer, JobErrorCodes.AttemptsExhausted, cancellationToken), cancellationToken)
                .ConfigureAwait(false));
        }

        // 2. Eligible pointers, one claim at a time: Start → (external step) → Complete.
        var claimed = 0;
        while (claimed < options.MaxJobsPerCycle)
        {
            var next = await queue.ClaimEligibleAsync(1, cancellationToken).ConfigureAwait(false);
            if (next.Count == 0)
            {
                break;
            }

            claimed++;
            var pointer = next[0];
            outcomes.Add(await GuardAsync(pointer, () => ExecuteAsync(pointer, cancellationToken), cancellationToken).ConfigureAwait(false));
        }

        return new JobCycleReport(exhausted.Count + claimed,
            outcomes.Count(o => o == Outcome.Succeeded), outcomes.Count(o => o == Outcome.Retried), outcomes.Count(o => o == Outcome.Dead),
            outcomes.Count(o => o == Outcome.Reconciled), outcomes.Count(o => o == Outcome.Abandoned));
    }

    /// <summary>Per-pointer exception boundary plus lease heartbeat (every lease / 3) while the pointer is processed.</summary>
    private async Task<Outcome> GuardAsync(ClaimedPointer pointer, Func<Task<Outcome>> work, CancellationToken cancellationToken)
    {
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = HeartbeatAsync(pointer, heartbeatStop.Token);
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // a poison job must not stop the worker; the lease expires and the pointer is retried
        catch (Exception)
#pragma warning restore CA1031
        {
            return Outcome.Abandoned;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task HeartbeatAsync(ClaimedPointer pointer, CancellationToken stop)
    {
        var interval = TimeSpan.FromTicks(Math.Max(options.Lease.Ticks / 3, TimeSpan.FromMilliseconds(100).Ticks));
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(interval, stop).ConfigureAwait(false);
            if (!await queue.RenewAsync(pointer, stop).ConfigureAwait(false))
            {
                return; // lease lost: CompleteJob's lease re-verification will roll the attempt back
            }
        }
    }

    private async Task<Outcome> FinalizeAsync(ClaimedPointer pointer, string code, CancellationToken cancellationToken)
    {
        var outcome = await SendAsync(new FinalizeDeadJobCommand(pointer, code), cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccess || !await CompleteQueueAsync(pointer, outcome.Value.Status, cancellationToken).ConfigureAwait(false))
        {
            return Outcome.Abandoned;
        }

        return outcome.Value.Result == CompleteJobResult.AlreadyTerminal ? Outcome.Reconciled : Outcome.Dead;
    }

    private async Task<Outcome> ExecuteAsync(ClaimedPointer pointer, CancellationToken cancellationToken)
    {
        var start = await SendAsync(new StartJobCommand(pointer), cancellationToken).ConfigureAwait(false);
        if (!start.IsSuccess)
        {
            return Outcome.Abandoned; // e.g. lease no longer held at authorization; it expires and is reclaimed
        }

        switch (start.Value.Result)
        {
            case StartJobResult.AlreadyTerminal:
                return await CompleteQueueAsync(pointer, start.Value.Status, cancellationToken).ConfigureAwait(false) ? Outcome.Reconciled : Outcome.Abandoned;
            case StartJobResult.Superseded or StartJobResult.LeaseLost:
                return Outcome.Abandoned;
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
                return completion.Value.Result == CompleteJobResult.Completed ? Outcome.Succeeded : Outcome.Reconciled;
            }

            return Outcome.Abandoned;
        }

        // Failure: retry with backoff while attempts remain, otherwise dead-letter (both fenced).
        if (pointer.Attempt < pointer.MaxAttempts)
        {
            var recorded = await SendAsync(new CompleteJobCommand(pointer, JobCompletionKind.RetryScheduled, JobErrorCodes.HandlerFailed), cancellationToken)
                .ConfigureAwait(false);
            return recorded.IsSuccess && recorded.Value.Result == CompleteJobResult.Completed
                && await queue.RetryAsync(pointer, backoff.Delay(pointer.Attempt, Random.Shared.NextDouble()), cancellationToken).ConfigureAwait(false)
                ? Outcome.Retried
                : Outcome.Abandoned;
        }

        return await FinalizeAsync(pointer, JobErrorCodes.HandlerFailed, cancellationToken).ConfigureAwait(false);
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
}

public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Outbox, messaging context and the registry (API and Worker). Idempotency stays on the fail-closed store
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
        services.TryAddScoped<IOutbox, Outbox>();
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
    /// The worker job runtime (Worker host only): scheduler data source, queue client, lease verifier, the three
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
        services.AddCommandHandler<CompleteJobCommand, CompleteJobOutcome, CompleteJobHandler>();
        services.AddCommandHandler<FinalizeDeadJobCommand, CompleteJobOutcome, FinalizeDeadJobHandler>();
        services.AddRequestAuthorizer<StartJobCommand, WorkerJobAuthorizer>();
        services.AddRequestAuthorizer<CompleteJobCommand, WorkerJobAuthorizer>();
        services.AddRequestAuthorizer<FinalizeDeadJobCommand, WorkerJobAuthorizer>();
        services.AddConsumerCatchUpRuntime(); // ADR-016 Amendment A1 (U01): Worker-only, like the rest of the job runtime
        return services;
    }
}
