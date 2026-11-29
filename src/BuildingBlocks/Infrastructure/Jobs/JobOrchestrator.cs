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
/// <c>Enter()</c> and one unit of work per command. It never holds a tenant transaction across commands, and
/// external provider calls (none in F04: only DB-only job types ship) would run here, between Start and Complete.
/// </summary>
public sealed class JobOrchestrator(IServiceScopeFactory scopes, DispatchQueueClient queue, RetryBackoffOptions backoff)
{
    /// <summary>Test seam: a step can be skipped to simulate a crash between the tenant commit and queue completion.</summary>
    internal Func<ClaimedPointer, bool>? SkipQueueCompletion { get; set; }

    public async Task<JobCycleReport> RunOnceAsync(CancellationToken cancellationToken)
    {
        int succeeded = 0, retried = 0, dead = 0, reconciled = 0, abandoned = 0;

        // 1. Bounded exhausted claim: finalization only, never execution (ADR-016 §4.2).
        var exhausted = await queue.ClaimExhaustedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pointer in exhausted)
        {
            var outcome = await SendAsync(new FinalizeDeadJobCommand(pointer, JobErrorCodes.AttemptsExhausted), cancellationToken).ConfigureAwait(false);
            if (!outcome.IsSuccess)
            {
                abandoned++;
                continue;
            }

            if (await CompleteQueueAsync(pointer, outcome.Value.Status, cancellationToken).ConfigureAwait(false))
            {
                if (outcome.Value.Result == CompleteJobResult.AlreadyTerminal)
                {
                    reconciled++;
                }
                else
                {
                    dead++;
                }
            }
        }

        // 2. Eligible claim: Start → (external step) → Complete.
        var claimed = await queue.ClaimEligibleAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pointer in claimed)
        {
            var start = await SendAsync(new StartJobCommand(pointer), cancellationToken).ConfigureAwait(false);
            if (!start.IsSuccess)
            {
                abandoned++; // e.g. lease no longer held at authorization; the lease will expire and be reclaimed
                continue;
            }

            switch (start.Value.Result)
            {
                case StartJobResult.AlreadyTerminal:
                    if (await CompleteQueueAsync(pointer, start.Value.Status, cancellationToken).ConfigureAwait(false))
                    {
                        reconciled++;
                    }

                    continue;
                case StartJobResult.Superseded or StartJobResult.LeaseLost:
                    abandoned++;
                    continue;
            }

            // DB-only job types complete with their effect in CompleteJob's own unit of work.
            Result<CompleteJobOutcome> completion;
            try
            {
                completion = await SendAsync(new CompleteJobCommand(pointer, JobCompletionKind.Succeeded), cancellationToken).ConfigureAwait(false);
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
                    if (completion.Value.Result == CompleteJobResult.Completed)
                    {
                        succeeded++;
                    }
                    else
                    {
                        reconciled++;
                    }
                }
                else
                {
                    abandoned++;
                }

                continue;
            }

            // Failure: retry with backoff while attempts remain, otherwise dead-letter (both fenced).
            if (pointer.Attempt < pointer.MaxAttempts)
            {
                var recorded = await SendAsync(new CompleteJobCommand(pointer, JobCompletionKind.RetryScheduled, JobErrorCodes.HandlerFailed), cancellationToken)
                    .ConfigureAwait(false);
                if (recorded.IsSuccess && recorded.Value.Result == CompleteJobResult.Completed
                    && await queue.RetryAsync(pointer, backoff.Delay(pointer.Attempt, Random.Shared.NextDouble()), cancellationToken).ConfigureAwait(false))
                {
                    retried++;
                    continue;
                }

                abandoned++;
                continue;
            }

            var finalized = await SendAsync(new FinalizeDeadJobCommand(pointer, JobErrorCodes.HandlerFailed), cancellationToken).ConfigureAwait(false);
            if (finalized.IsSuccess && await CompleteQueueAsync(pointer, finalized.Value.Status, cancellationToken).ConfigureAwait(false))
            {
                dead++;
            }
            else
            {
                abandoned++;
            }
        }

        return new JobCycleReport(exhausted.Count + claimed.Count, succeeded, retried, dead, reconciled, abandoned);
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
        return services;
    }
}
