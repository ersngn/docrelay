using System.Text.Json;
using DocRelay.Audit.Application;
using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using DocRelay.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests.Audit;

/// <summary>
/// U01 kit: the W02 kit (real business sessions, an owner-created workspace on an isolated PostgreSQL 17.8 database with the
/// runtime roles) plus the real Worker composition on the same database (F04 orchestrator, the <c>audit.recorder</c> consumer and
/// the consumer catch-up on the real <c>docrelay_scheduler</c> login), administrator fixtures for historical outbox rows, and a
/// direct consumer call in a tenant unit of work of the API composition (for redelivery, concurrency and fault cases the inbox
/// would otherwise hide). Synthetic data only.
/// </summary>
internal sealed class AuditTestKit : IAsyncDisposable
{
    private static readonly string[] DevelopmentArgs = ["--environment", Environments.Development];
    private readonly Dictionary<int, IHost> _workers = [];

    private AuditTestKit(WorkspaceSettingsKit settings) => Settings = settings;

    public WorkspaceSettingsKit Settings { get; }

    public TestApiHost Host => Settings.Host;

    public SignedInUser Owner => Settings.Owner;

    public Guid WorkspaceId => Settings.WorkspaceId;

    public IsolatedDatabase Db => Settings.Db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<AuditTestKit> CreateAsync(PostgresFixture fixture, string owner, Action<IServiceCollection>? afterComposition = null,
        IDictionary<string, string?>? overrides = null) =>
        new(await WorkspaceSettingsKit.CreateAsync(fixture, owner, overrides, afterComposition));

    private readonly List<IHost> _custom = [];

    /// <summary>The real Worker composition on the kit's database; <paramref name="maxAttempts"/> bounds the delivery attempts.</summary>
    public IHost Worker(int maxAttempts = 8)
    {
        if (!_workers.TryGetValue(maxAttempts, out var worker))
        {
            worker = Build(maxAttempts, null);
            _workers[maxAttempts] = worker;
        }

        return worker;
    }

    /// <summary>
    /// A separate real Worker with a test change to its composition (a fault interceptor, a log capture), disposed with the kit;
    /// <paramref name="args"/> adds configuration (for example log levels).
    /// </summary>
    public IHost CustomWorker(Action<IServiceCollection> configure, int maxAttempts = 8, params string[] args)
    {
        var worker = Build(maxAttempts, configure, args);
        _custom.Add(worker);
        return worker;
    }

    private IHost Build(int maxAttempts, Action<IServiceCollection>? configure, string[]? args = null)
    {
        var builder = WorkerHost.CreateBuilder([.. DevelopmentArgs, .. args ?? [],
            $"--ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}", Db.RuntimeConnectionString,
            $"--ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}", Db.ControlConnectionString,
            $"--ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}", Db.SchedulerConnectionString]);
        builder.Services.Replace(ServiceDescriptor.Singleton(new JobRuntimeOptions { MaxAttempts = maxAttempts }));
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    /// <summary>Sends a System-actor request through the Worker's pipeline in a new scope (as the catch-up does).</summary>
    public async Task<Result<T>> SendAsync<T>(DocRelay.BuildingBlocks.Application.Cqrs.ICommand<T> command, IHost? worker = null)
    {
        await using var scope = (worker ?? Worker()).Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Cqrs.IDispatcher>().SendAsync(command, Ct);
    }

    public async Task<Result<T>> QueryAsync<T>(DocRelay.BuildingBlocks.Application.Cqrs.IQuery<T> query, IHost? worker = null)
    {
        await using var scope = (worker ?? Worker()).Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Cqrs.IDispatcher>().QueryAsync(query, Ct);
    }

    /// <summary>Drains every claimable job with the real Worker; returns the number of claims.</summary>
    public async Task<int> DrainAsync(int maxAttempts = 8, IHost? worker = null)
    {
        var orchestrator = (worker ?? Worker(maxAttempts)).Services.GetRequiredService<JobOrchestrator>();
        var claimed = 0;
        for (var cycle = 0; cycle < 50; cycle++)
        {
            var report = await orchestrator.RunOnceAsync(Ct);
            claimed += report.Claimed;
            if (report.Claimed == 0)
            {
                return claimed;
            }
        }

        Assert.Fail("The queue did not drain.");
        return claimed;
    }

    /// <summary>One catch-up pass of the real Worker (scheduler login for metadata, System-actor requests for tenant work).</summary>
    public async Task<CatchUpPassReport> PassAsync(DateTimeOffset? cutover = null, int verificationPage = 500, int maxAttempts = 8, IHost? worker = null)
    {
        var catchUp = (worker ?? Worker(maxAttempts)).Services.GetRequiredService<ConsumerCatchUp>();
        catchUp.VerificationPage = verificationPage;
        return Assert.Single(await catchUp.RunPassAsync(cutover, Ct));
    }

    /// <summary>A pass, then a drain, until a pass creates nothing (each created delivery runs once).</summary>
    public async Task CatchUpAndDrainAsync(int maxAttempts = 8)
    {
        for (var round = 0; round < 10; round++)
        {
            var report = await PassAsync(maxAttempts: maxAttempts);
            await DrainAsync(maxAttempts);
            if (report.DeliveriesCreated == 0)
            {
                return;
            }
        }

        Assert.Fail("The catch-up did not settle.");
    }

    public CatchUpQueries Queries => Worker().Services.GetRequiredService<CatchUpQueries>();

    public static CatchUpSubscription Subscription { get; } = new(AuditRequested.Name, AuditRecorder.Consumer);

    public Task<DateTimeOffset> ClockAsync() => Admin.ScalarAsync<DateTimeOffset>(Db, "SELECT clock_timestamp()");

    /// <summary>The v1 payload text exactly as a pre-U01 producer stored it: the six properties of the <c>a189780</c> contract.</summary>
    public static string LegacyPayload(string action, Guid workspace, Guid actor, string resourceType, Guid resource, DateTimeOffset at) =>
        JsonSerializer.Serialize(new LegacyV1(action, workspace, actor, resourceType, resource, at), IntegrationEventServiceCollectionExtensions.PayloadJson);

    /// <summary>A legacy <c>workspace.updated</c> payload naming <paramref name="workspace"/> (actor and resource synthetic).</summary>
    public static string LegacyPayload(Guid workspace) => LegacyPayload("workspace.updated", workspace, Guid.CreateVersion7(), "workspace", workspace, DateTimeOffset.UtcNow);

    /// <summary>
    /// A historical outbox row written by the administrator fixture (as a pre-U01 producer left it): <c>published</c> by default,
    /// with no delivery job, its id a UUIDv7 of <paramref name="idTime"/> (the backfill set is defined by that timestamp).
    /// </summary>
    public async Task<Guid> OutboxAsync(Guid workspace, string payload, DateTimeOffset? idTime = null, short schemaVersion = 1, string status = "published",
        Guid? correlation = null, string eventType = AuditRequested.Name)
    {
        var id = Guid.CreateVersion7(idTime ?? DateTimeOffset.UtcNow);
        await Admin.ExecAsync(Db, """
            INSERT INTO messaging.outbox_messages (id, workspace_id, event_type, schema_version, aggregate_id, aggregate_version, correlation_id, payload, status, published_at)
            VALUES ($1, $2, $3, $4, $2, 1, $5, $6::jsonb, $7, CASE WHEN $7 = 'published' THEN now() END)
            """, id, workspace, eventType, schemaVersion, correlation ?? Guid.CreateVersion7(), payload, status);
        return id;
    }

    /// <summary>A queued publish job and pointer for <paramref name="outboxId"/> (a publish that runs again, e.g. after a lease loss).</summary>
    public Task QueuedPublishAsync(Guid workspace, Guid outboxId) => Admin.ExecAsync(Db, """
        WITH job AS (
          INSERT INTO messaging.jobs (id, workspace_id, job_type, resource_id, idempotency_key, payload, status)
          VALUES ($1, $2, 'outbox.publish', $3, 'outbox:' || replace($3::text, '-', ''), '{}'::jsonb, 'queued') RETURNING id, workspace_id)
        INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id) SELECT $4, workspace_id, id FROM job
        """, Guid.CreateVersion7(), workspace, outboxId, Guid.CreateVersion7());

    /// <summary>The delivery key of <paramref name="outboxId"/> for <c>audit.recorder</c>.</summary>
    public static string DeliveryKey(Guid outboxId) => DeliveryJobs.Key(outboxId, AuditRecorder.Consumer);

    /// <summary>Marks the publish of <paramref name="outboxId"/> dead (outbox stays <c>pending</c>; its <c>outbox:{id}</c> job dead).</summary>
    public Task DeadPublishAsync(Guid workspace, Guid outboxId, string status = "dead") => Admin.ExecAsync(Db, """
        INSERT INTO messaging.jobs (id, workspace_id, job_type, resource_id, idempotency_key, payload, status, last_error_code)
        VALUES ($1, $2, 'outbox.publish', $3, 'outbox:' || replace($3::text, '-', ''), '{}'::jsonb, $4, 'handler_failed')
        """, Guid.CreateVersion7(), workspace, outboxId, status);

    /// <summary>Every audit row of <paramref name="workspace"/>: actor, action, resource, outcome, reason, source, correlation, occurrence.</summary>
    public Task<List<string>> RowsAsync(Guid workspace) => Admin.ColumnAsync<string>(Db, """
        SELECT actor_type || '|' || coalesce(actor_id::text, '') || '|' || action_code || '|' || resource_type || '|' || coalesce(resource_id::text, '')
               || '|' || outcome || '|' || coalesce(reason_code, '') || '|' || source_event_id || '|' || correlation_id || '|'
               || to_char(occurred_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US')
        FROM audit.audit_events WHERE workspace_id = $1 ORDER BY occurred_at, id
        """, workspace);

    public Task<long> AuditCountAsync() => Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM audit.audit_events");

    /// <summary>The status of every delivery job of the consumer for <paramref name="outboxId"/>.</summary>
    public Task<List<string>> DeliveryStatusAsync(Guid outboxId) => Admin.ColumnAsync<string>(Db,
        "SELECT status FROM messaging.jobs WHERE job_type = 'event.deliver' AND idempotency_key = 'deliver:' || replace($1::text, '-', '') || ':audit.recorder'", outboxId);

    public string ActivityPath(Guid? workspace = null, string query = "") => $"/workspaces/{workspace ?? WorkspaceId:D}/activity{query}";

    public Task<HttpResponseMessage> ListAsync(SessionBrowser browser, string query = "", Guid? workspace = null) =>
        browser.SendAsync(HttpMethod.Get, ActivityPath(workspace, query), null);

    /// <summary>
    /// Calls <c>audit.recorder</c> once in its own tenant unit of work of the API composition scoped to <paramref name="scopeWorkspace"/>
    /// (as the delivery job does). A failure result rolls back; an exception propagates after rollback; <paramref name="rollback"/>
    /// rolls back a success too (a lost lease after the effect); <paramref name="beforeCommit"/> runs after the effect.
    /// </summary>
    public async Task<Result<bool>> DeliverAsync(Guid scopeWorkspace, AuditRequested payload, Guid? eventId = null, Guid? correlation = null,
        int schemaVersion = 1, Func<Task>? beforeCommit = null, bool rollback = false, TestApiHost? host = null)
    {
        using var scope = (host ?? Host).Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(scopeWorkspace);
        var handler = scope.ServiceProvider.GetRequiredService<AuditRecorder>();
        var context = new IntegrationEventContext(eventId ?? Guid.CreateVersion7(), AuditRequested.Name, schemaVersion, scopeWorkspace,
            new IntegrationEventMetadata(payload.ResourceId, 1, correlation ?? Guid.CreateVersion7()), DateTimeOffset.UtcNow);
        return await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
        {
            var result = await handler.HandleAsync(context, payload, ct);
            if (result.IsSuccess && beforeCommit is not null)
            {
                await beforeCommit();
            }

            return result.IsSuccess && !rollback ? TransactionOutcome.Commit(result) : TransactionOutcome.Rollback(result);
        }, Ct);
    }

    /// <summary>A legacy-shaped event for <paramref name="workspace"/> (a W02 rename).</summary>
    public static AuditRequested Event(Guid workspace, Guid? actor = null, DateTimeOffset? at = null, string action = "workspace.updated",
        string resourceType = "workspace", string? outcome = null, string? reason = null, Guid? payloadWorkspace = null) =>
        new(action, payloadWorkspace ?? workspace, actor ?? Guid.CreateVersion7(), resourceType, workspace, at ?? DateTimeOffset.UtcNow, outcome, reason);

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers.Values.Concat(_custom))
        {
            worker.Dispose();
        }

        await Settings.DisposeAsync();
    }

    /// <summary>The v1 contract as it stood at <c>a189780</c> (six properties).</summary>
    private sealed record LegacyV1(string Action, Guid WorkspaceId, Guid ActorUserId, string ResourceType, Guid ResourceId, DateTimeOffset OccurredAt);
}
