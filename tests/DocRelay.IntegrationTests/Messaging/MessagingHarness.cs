using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>Synthetic integration event contract (a module Contracts record in production).</summary>
public sealed record ProbeParentCreated(Guid ParentId);

/// <summary>Fault switches shared by one harness (test-only).</summary>
internal sealed class Faults
{
    public bool ThrowAfterWrites { get; set; }

    public bool FailAfterWrites { get; set; }

    public bool FailComplete { get; set; }

    public bool KillConnection { get; set; }

    public bool PoisonConsumer { get; set; }

    public TimeSpan ConsumerDelay { get; set; }

    /// <summary>When set, the CreateParent handler locks this probe parent row (FOR UPDATE) after its writes.</summary>
    public Guid? LockParent { get; set; }

    public Func<NpgsqlConnection>? Admin { get; set; }

    /// <summary>P1-E: runs after every write of the handler (for example, cancels the request token before the commit).</summary>
    public Action? AfterWrites { get; set; }

    /// <summary>P1-E: writes the parent under another workspace id (RLS WITH CHECK rejects it in SaveChanges).</summary>
    public Guid? ForeignWorkspace { get; set; }

    /// <summary>P1-E: runs right after a probe SaveChanges completed (the window just before a standalone commit).</summary>
    public Action? AfterSave { get; set; }

    /// <summary>P1-E §7 characterization: the handler catches a failed raw statement and still reports success.</summary>
    public bool SwallowDatabaseError { get; set; }
}

/// <summary>Idempotent probe mutation: inserts a parent (business effect) and an outbox event, atomically.</summary>
internal sealed record CreateParent(Guid WorkspaceSelector, string Name, IdempotencyRequest Idempotency) : ICommand<Guid>, IIdempotentCommand;

internal sealed class CreateParentAuthorizer : IRequestAuthorizer<CreateParent>
{
    public Task<AuthorizationDecision> AuthorizeAsync(CreateParent request, ICurrentActor actor, CancellationToken cancellationToken) =>
        Task.FromResult(actor.SubjectId == "member" ? AuthorizationDecision.AllowWorkspace(request.WorkspaceSelector) : AuthorizationDecision.Deny(Error.NotFound));
}

internal sealed class CreateParentHandler(ProbeDbContext probe, IOutbox outbox, Faults faults)
    : ICommandHandler<CreateParent, Guid>, IIdempotentHandler<CreateParent, Guid>
{
    public async Task<Result<Guid>> HandleAsync(CreateParent command, CancellationToken cancellationToken)
    {
        var id = Guid.CreateVersion7();
        await probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = id, WorkspaceId = faults.ForeignWorkspace ?? command.WorkspaceSelector, Name = command.Name });
            await probe.SaveChangesAsync(ct);
            if (faults.LockParent is { } locked)
            {
                _ = await probe.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM tenancy_probe.parents WHERE id = {locked} FOR UPDATE").ToListAsync(ct);
            }

            if (faults.KillConnection)
            {
                var pid = await probe.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(ct);
                await using var admin = faults.Admin!();
                await admin.OpenAsync(ct);
                await using var kill = new NpgsqlCommand("SELECT pg_terminate_backend($1)", admin);
                kill.Parameters.Add(new NpgsqlParameter { Value = pid });
                await kill.ExecuteNonQueryAsync(ct);
            }
        }, cancellationToken);
        await outbox.EnqueueAsync(new ProbeParentCreated(id), new IntegrationEventMetadata(id, 1, Guid.CreateVersion7()), cancellationToken);
        if (faults.SwallowDatabaseError)
        {
            try
            {
                await probe.ExecuteInTenantTransactionAsync(ct => probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", ct), cancellationToken);
            }
            catch (Exception)
            {
                // Deliberately wrong handler code (characterization): PostgreSQL has aborted the transaction.
            }
        }

        faults.AfterWrites?.Invoke();

        if (faults.ThrowAfterWrites)
        {
            throw new InvalidOperationException("simulated failure after writes");
        }

        return faults.FailAfterWrites ? new Error(ErrorCodes.StateConflict) : id;
    }

    public IdempotencyReceipt CreateReceipt(Guid result) => new(result, 201);

    public Task<Result<Guid>> ReplayAsync(CreateParent command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        Task.FromResult<Result<Guid>>(receipt.ResourceId!.Value);
}

/// <summary>Consumer effect: one child row per delivery; countable per parent.</summary>
internal sealed class ParentCreatedConsumer(ProbeDbContext probe, Faults faults) : IIntegrationEventHandler<ProbeParentCreated>
{
    public const string Name = "probe.child-writer";

    public async Task<Result<bool>> HandleAsync(IntegrationEventContext context, ProbeParentCreated payload, CancellationToken cancellationToken)
    {
        if (faults.PoisonConsumer)
        {
            throw new InvalidOperationException("sensitive-looking text: user@example.test token=abc123");
        }

        if (faults.ConsumerDelay > TimeSpan.Zero)
        {
            await Task.Delay(faults.ConsumerDelay, cancellationToken);
        }

        await probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Children.Add(new ProbeChild { Id = Guid.CreateVersion7(), WorkspaceId = context.WorkspaceId, ParentId = payload.ParentId, Label = "consumer" });
            await probe.SaveChangesAsync(ct);
        }, cancellationToken);
        return true;
    }
}

/// <summary>Store decorator for U10 (CompleteAsync throws).</summary>
internal sealed class FaultingStore(PostgresIdempotencyStore inner, Faults faults) : IIdempotencyStore
{
    public Task<IdempotencyReservation> ReserveAsync(IdempotencyScope scope, ReadOnlyMemory<byte> fingerprint, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        inner.ReserveAsync(scope, fingerprint, expiresAt, cancellationToken);

    public Task CompleteAsync(IdempotencyScope scope, Guid reservationId, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        faults.FailComplete ? throw new InvalidOperationException("simulated receipt failure") : inner.CompleteAsync(scope, reservationId, receipt, cancellationToken);

    public Task AbandonAsync(IdempotencyScope scope, Guid reservationId, CancellationToken cancellationToken) =>
        inner.AbandonAsync(scope, reservationId, cancellationToken);
}

/// <summary>Wraps the real lease verifier; a script can force "lost" on the Nth call (fault injection).</summary>
internal sealed class ScriptedLeases : BuildingBlocks.Application.Jobs.ILeaseVerifier
{
    private int _calls;

    public BuildingBlocks.Application.Jobs.ILeaseVerifier? Inner { get; set; }

    /// <summary>Call numbers (1-based) that report a lost lease.</summary>
    public HashSet<int> LoseOnCall { get; } = [];

    /// <summary>Call numbers (1-based) that throw (a failing scheduler connection).</summary>
    public HashSet<int> ThrowOnCall { get; } = [];

    public int Calls => _calls;

    public async Task<bool> IsHeldAsync(BuildingBlocks.Application.Jobs.ClaimedPointer pointer, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _calls);
        if (ThrowOnCall.Contains(call))
        {
            throw new InvalidOperationException("simulated scheduler failure");
        }

        return !LoseOnCall.Contains(call) && await Inner!.IsHeldAsync(pointer, cancellationToken);
    }
}

internal sealed class MemberActor(string subject) : ICurrentActor
{
    public bool IsAuthenticated => true;

    public ActorAudience Audience => ActorAudience.Business;

    public string? SubjectId => subject;
}

/// <summary>P1-E test hook: invokes <see cref="Faults.AfterSave"/> once SaveChanges has completed.</summary>
internal sealed class SavedChangesHook(Faults faults) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public override ValueTask<int> SavedChangesAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        faults.AfterSave?.Invoke();
        return ValueTask.FromResult(result);
    }
}

/// <summary>
/// Two service graphs on the same database: <see cref="Api"/> (a business actor, durable idempotency) and
/// <see cref="Worker"/> (job runtime, System actor), each composed exactly as the hosts compose them.
/// </summary>
internal sealed class MessagingHarness : IAsyncDisposable
{
    private readonly IDatabaseEndpoints _db;

    private MessagingHarness(IDatabaseEndpoints db, ServiceProvider api, ServiceProvider worker, Faults faults)
    {
        _db = db;
        Api = api;
        Worker = worker;
        Faults = faults;
    }

    public ServiceProvider Api { get; }

    public ServiceProvider Worker { get; }

    public Faults Faults { get; }

    public JobOrchestrator Orchestrator => Worker.GetRequiredService<JobOrchestrator>();

    public static MessagingHarness Create(IDatabaseEndpoints db, string subject = "member", JobRuntimeOptions? options = null,
        Action<NpgsqlConnectionStringBuilder>? runtime = null, bool faultingStore = false, ScriptedLeases? leases = null,
        TimeProvider? hostClock = null, Action<IServiceCollection>? configureApi = null, Action<IServiceCollection>? configure = null,
        Action<IServiceCollection>? configureWorker = null)
    {
        var faults = new Faults { Admin = () => new NpgsqlConnection(db.AdminConnectionString) };
        var runtimeCsb = new NpgsqlConnectionStringBuilder(db.RuntimeConnectionString);
        runtime?.Invoke(runtimeCsb);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = runtimeCsb.ConnectionString,
            [$"ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}"] = db.SchedulerConnectionString,
        }).Build();
        options ??= new JobRuntimeOptions();

        // Application clock aligned to the database clock (available_at vs now(); see DatabaseAlignedClock).
        // hostClock simulates a skewed test host (regression tests only).
        var clock = DatabaseAlignedClock.Measure(db.AdminConnectionString, hostClock ?? TimeProvider.System);

        ServiceProvider Build(bool worker)
        {
            var services = new ServiceCollection();
            services.AddSingleton(TestPools.From(runtimeCsb)); // the pool size a test asks for (the data source forces its own)
            services.AddSingleton(faults);
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(options);
            services.AddDocRelayCqrs();
            services.AddDocRelayMessaging(configuration, durableIdempotency: true);
            services.AddTenantDbContext<ProbeDbContext>(ProbeDbContext.SchemaName);
            services.ConfigureDbContext<ProbeDbContext>(o => o.AddInterceptors(new SavedChangesHook(faults)));
            services.AddIntegrationEvent<ProbeParentCreated>("probe.parent_created");
            services.AddIntegrationEventHandler<ProbeParentCreated, ParentCreatedConsumer>("probe.parent_created", ParentCreatedConsumer.Name);
            if (worker)
            {
                services.AddDocRelayJobRuntime(configuration);
                services.AddSingleton(new BuildingBlocks.Application.Jobs.RetryBackoffOptions { Base = TimeSpan.Zero, Cap = TimeSpan.Zero });
                if (leases is not null)
                {
                    services.AddSingleton(leases);
                    services.Replace(ServiceDescriptor.Singleton<BuildingBlocks.Application.Jobs.ILeaseVerifier>(sp =>
                    {
                        var scripted = sp.GetRequiredService<ScriptedLeases>();
                        scripted.Inner = sp.GetRequiredService<DispatchQueueClient>();
                        return scripted;
                    }));
                }
            }
            else
            {
                services.Replace(ServiceDescriptor.Scoped<ICurrentActor>(_ => new MemberActor(subject)));
                services.AddCommandHandler<CreateParent, Guid, CreateParentHandler>();
                services.AddRequestAuthorizer<CreateParent, CreateParentAuthorizer>();
                if (faultingStore)
                {
                    services.Replace(ServiceDescriptor.Scoped<IIdempotencyStore, FaultingStore>());
                }

                configureApi?.Invoke(services);
            }

            configure?.Invoke(services); // both graphs
            if (worker)
            {
                configureWorker?.Invoke(services);
            }

            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        }

        return new MessagingHarness(db, Build(worker: false), Build(worker: true), faults);
    }

    /// <summary>Seeds a registry row (admin, test fixture only) and the matching probe registry row.</summary>
    private readonly List<Guid> _seeded = [];

    public async Task SeedWorkspaceAsync(Guid workspace)
    {
        _seeded.Add(workspace);
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code)
            VALUES ($1, 'Synthetic', $2, 'en', 'UTC', 'TR', 'TRY', 'eu') ON CONFLICT DO NOTHING;
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = workspace });
        command.Parameters.Add(new NpgsqlParameter { Value = "slug-" + workspace.ToString("N") });
        await command.ExecuteNonQueryAsync(Ct);
        await using var probe = new NpgsqlCommand("INSERT INTO tenancy_probe.workspaces (id, name) VALUES ($1, 'synthetic') ON CONFLICT DO NOTHING", connection);
        probe.Parameters.Add(new NpgsqlParameter { Value = workspace });
        await probe.ExecuteNonQueryAsync(Ct);
    }

    public static IdempotencyRequest Key(string key, string payload) =>
        new("probe.parents.create", key, IdempotencyFingerprint.Compute("probe.parents.create", "probe", System.Text.Encoding.UTF8.GetBytes(payload), null));

    public async Task<Result<Guid>> CreateParentAsync(Guid workspace, string name, string key)
    {
        await using var scope = Api.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new CreateParent(workspace, name, Key(key, name)), Ct);
    }

    /// <summary>Runs orchestrator cycles until nothing is claimed (bounded).</summary>
    public async Task<List<JobCycleReport>> DrainAsync(int maxCycles = 20)
    {
        var reports = new List<JobCycleReport>();
        for (var i = 0; i < maxCycles; i++)
        {
            var report = await Orchestrator.RunOnceAsync(Ct);
            reports.Add(report);
            if (report.Claimed == 0)
            {
                break;
            }
        }

        return reports;
    }

    public async Task<long> AdminScalarAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task AdminExecAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    public DispatchQueueClient Queue => Worker.GetRequiredService<DispatchQueueClient>();

    public async Task<Result<TResult>> SendWorkerAsync<TResult>(ICommand<TResult> command)
    {
        await using var scope = Worker.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(command, Ct);
    }

    /// <summary>Creates a parent and runs the publish job, leaving exactly one queued delivery pointer for it.</summary>
    public async Task<(Guid Parent, Guid DeliveryJob)> ParentWithQueuedDeliveryAsync(Guid workspace)
    {
        var parent = (await CreateParentAsync(workspace, "p-" + Guid.NewGuid().ToString("N")[..8], "k-" + Guid.NewGuid().ToString("N"))).Value;
        var publish = (await Queue.ClaimEligibleAsync(Ct)).Single(p => p.WorkspaceHintId == workspace);
        Assert.Equal(BuildingBlocks.Application.Jobs.StartJobResult.Started, (await SendWorkerAsync(new BuildingBlocks.Application.Jobs.StartJobCommand(publish))).Value.Result);
        Assert.True((await SendWorkerAsync(new BuildingBlocks.Application.Jobs.CompleteJobCommand(publish, BuildingBlocks.Application.Jobs.JobCompletionKind.Succeeded))).IsSuccess);
        Assert.True(await Queue.CompleteAsync(publish, BuildingBlocks.Application.Jobs.JobStatus.Succeeded, Ct));
        var delivery = await AdminGuidAsync(
            "SELECT j.id FROM messaging.jobs j JOIN messaging.outbox_messages o ON o.id = j.resource_id WHERE j.workspace_id = $1 AND j.job_type = 'event.deliver' AND o.aggregate_id = $2",
            workspace, parent);
        return (parent, delivery);
    }

    public async Task<BuildingBlocks.Application.Jobs.ClaimedPointer> ClaimAsync(Guid jobId) =>
        (await Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == jobId);

    public async Task<Guid> AdminGuidAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return (Guid)(await command.ExecuteScalarAsync(Ct))!;
    }

    public async Task<(string Status, int Fence, long Version, string? Code)> JobStateAsync(Guid job)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT status, attempt_fence, version, last_error_code FROM messaging.jobs WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = job });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return (reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    public async Task<string> PointerStatusAsync(Guid job)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT status FROM messaging.dispatch_queue WHERE job_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = job });
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    public Task<long> ChildrenOfAsync(Guid parent) =>
        AdminScalarAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", parent);

    /// <summary>Expire every running lease of the workspace's pointers (simulates elapsed lease time).</summary>
    public Task ExpireLeasesAsync(Guid workspace) =>
        AdminExecAsync("UPDATE messaging.dispatch_queue SET lease_until = now() - interval '1 second' WHERE workspace_hint_id = $1 AND status = 'running'", workspace);

    public async ValueTask DisposeAsync()
    {
        // Claims are global: leave no claimable pointer behind for other tests.
        if (_seeded.Count > 0)
        {
            await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            await using var cleanup = new NpgsqlCommand("""
                UPDATE messaging.dispatch_queue SET status = 'cancelled', lease_token = NULL, lease_until = NULL
                WHERE workspace_hint_id = ANY ($1) AND status IN ('queued', 'running')
                """, connection);
            cleanup.Parameters.Add(new NpgsqlParameter { Value = _seeded.ToArray() });
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await Api.DisposeAsync();
        await Worker.DisposeAsync();
    }
}
