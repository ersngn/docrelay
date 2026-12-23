using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// A <see cref="MessagingHarness"/> with the test-only external job registered as a module registers one, on real PostgreSQL with the
/// real runtime and scheduler roles. Every log event of the Worker graph is captured at Trace.
/// </summary>
internal sealed class ExternalJobKit : IAsyncDisposable
{
    private const long CommitLock = 737373;

    private readonly IDatabaseEndpoints _db;

    private ExternalJobKit(IDatabaseEndpoints db, MessagingHarness harness, ExternalProbe probe, EventCapture logs, Guid workspace)
    {
        _db = db;
        H = harness;
        Probe = probe;
        Logs = logs;
        Workspace = workspace;
    }

    public MessagingHarness H { get; }

    public ExternalProbe Probe { get; }

    public EventCapture Logs { get; }

    public Guid Workspace { get; }

    public JobLaneRunner Runner => H.Worker.GetRequiredKeyedService<JobLaneRunner>(JobLane.Email);

    public static async Task<ExternalJobKit> CreateAsync(IDatabaseEndpoints db, JobRuntimeOptions? options = null, Action<NpgsqlConnectionStringBuilder>? runtime = null,
        ScriptedLeases? leases = null)
    {
        var probe = new ExternalProbe();
        var logs = new EventCapture();
        options ??= new JobRuntimeOptions();
        options.RecordingRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        var harness = MessagingHarness.Create(db, options: options, runtime: runtime, leases: leases, configure: services =>
        {
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            services.AddSingleton(probe);
            services.AddModuleJobType(ProbeJobs.Send).AddModuleJobType(ProbeJobs.SendOnce).AddModuleJobType(ProbeJobs.SendBriefly).AddModuleJobType(ProbeJobs.Note);
            services.AddExternalJob<ProbeSendHandler, ProbeExecutor>(ProbeJobs.Send);
            services.AddExternalJob<ProbeSendHandler, ProbeExecutor>(ProbeJobs.SendOnce);
            services.AddExternalJob<ProbeSendHandler, ProbeExecutor>(ProbeJobs.SendBriefly);
            services.AddDatabaseJob<ProbeNoteHandler>(ProbeJobs.Note);
            services.AddJobLaneGate<ProbeGate>(JobLane.Email);
        });
        harness.Worker.GetRequiredService<JobTypeRegistry>().EnsureWorkerReady();
        var workspace = Guid.CreateVersion7();
        await harness.SeedWorkspaceAsync(workspace);
        return new ExternalJobKit(db, harness, probe, logs, workspace);
    }

    /// <summary>Runs work in one tenant unit of work of the API graph.</summary>
    public async Task<T> InWorkspaceAsync<T>(Func<IServiceProvider, CancellationToken, Task<TransactionOutcome<T>>> work, Guid? workspace = null)
    {
        await using var scope = H.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace ?? Workspace);
        return await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(ct => work(scope.ServiceProvider, ct), Ct);
    }

    /// <summary>One item and its scheduled job, in one unit of work.</summary>
    public async Task<(Guid Item, Guid Job)> ScheduleAsync(ModuleJobType? type = null, DateTimeOffset? availableAt = null)
    {
        var item = Guid.CreateVersion7();
        var job = await InWorkspaceAsync(async (services, ct) =>
        {
            await AddItemAsync(services, item, ct);
            return TransactionOutcome.Commit(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(type ?? ProbeJobs.Send, item, availableAt, ct));
        });
        return (item, job);
    }

    public async Task AddItemAsync(IServiceProvider services, Guid item, CancellationToken ct)
    {
        var probe = services.GetRequiredService<ProbeDbContext>();
        var workspace = services.GetRequiredService<IWorkspaceScope>().WorkspaceId!.Value;
        await probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = item, WorkspaceId = workspace, Name = "queued" });
            await probe.SaveChangesAsync(c);
        }, ct);
    }

    public Task<JobStepReport?> RunEmailAsync(CancellationToken? token = null) => H.Orchestrator.RunNextAsync(JobLane.Email, token ?? Ct);

    public async Task<ClaimedPointer> ClaimEmailAsync() => Assert.Single(await H.Queue.ClaimEligibleAsync(1, JobLane.Email, Ct));

    /// <summary>The item's state and its attempt markers in order.</summary>
    public async Task<string> ItemAsync(Guid item)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT p.name || coalesce((SELECT ' [' || string_agg(c.label, ', ' ORDER BY c.label) || ']' FROM tenancy_probe.children c WHERE c.parent_id = p.id), '')
            FROM tenancy_probe.parents p WHERE p.id = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = item });
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Job status and code, then the pointer's status and attempts.</summary>
    public async Task<string> JobAsync(Guid job)
    {
        var state = await H.JobStateAsync(job);
        var attempts = await H.AdminScalarAsync("SELECT attempt_count FROM messaging.dispatch_queue WHERE job_id = $1", job);
        return $"{state.Status}/{state.Code ?? "-"} pointer {await H.PointerStatusAsync(job)} after {attempts}";
    }

    public Task ExpireLeasesAsync() => H.ExpireLeasesAsync(Workspace);

    /// <summary>
    /// Lets time pass for one pointer: its lease and its due time move back by <paramref name="by"/>, so what is left of either stays
    /// exactly what the runtime wrote, minus the time that passed. (<see cref="ExpireLeasesAsync"/> ends a lease whatever its length.)
    /// </summary>
    public Task ElapseAsync(Guid job, TimeSpan by) =>
        H.AdminExecAsync("UPDATE messaging.dispatch_queue SET lease_until = lease_until - $2, available_at = available_at - $2 WHERE job_id = $1", job, by);

    /// <summary>Holds every COMMIT that wrote an attempt marker (<paramref name="operation"/> INSERT or UPDATE), or a row of another
    /// probe <paramref name="table"/>, on an advisory lock.</summary>
    public async Task InstallCommitHoldAsync(string operation, string table = "children")
    {
        await H.AdminExecAsync($"""
            CREATE FUNCTION tenancy_probe.marker_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              PERFORM pg_advisory_lock({CommitLock});
              PERFORM pg_advisory_unlock({CommitLock});
              RETURN NULL;
            END $$;
            """);
        await H.AdminExecAsync($"""
            CREATE CONSTRAINT TRIGGER marker_hook AFTER {operation} ON tenancy_probe.{table}
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.marker_hook();
            """);
    }

    public Task<Task<T>> DuringCommitAsync<T>(Func<Task<T>> operation, Func<NpgsqlConnection, Task> whileHeld) =>
        CommitHold.RunAsync(_db.AdminConnectionString, CommitLock, "docrelay_app", operation, (_, admin) => whileHeld(admin), Ct);

    /// <summary>Waits for an observed database state (never a fixed sleep).</summary>
    public async Task UntilAsync(string sql, string what, params object[] values)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await H.AdminScalarAsync(sql, values) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, $"never observed: {what}");
            await Task.Delay(20, Ct);
        }
    }

    public void AssertNothingLeaked()
    {
        Assert.NotEmpty(Logs.Events);
        Assert.DoesNotContain(Logs.Lines, l => l.Contains(ExternalProbe.Secret, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Logs.Events, e => e.Fields.Values.Any(v => v.Contains(ExternalProbe.Secret, StringComparison.OrdinalIgnoreCase)));
    }

    public ValueTask DisposeAsync() => H.DisposeAsync();
}
