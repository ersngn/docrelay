using System.Text.Json;
using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Worker;
using DocRelay.Workspaces.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W01's integration events (design §12.2 C2, C3; ADR-015 A9, owner decision D-18): the exact contracts both hosts compose,
/// and the fate of the pre-U01 audit intent through the real F04 publish step.
/// </summary>
public sealed class WorkspaceEventTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly string[] DevelopmentArgs = ["--environment", Environments.Development];
    private WorkspaceTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceEventTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    /// <summary>
    /// C2: the API host and the Worker host each register exactly <c>workspaces.workspace_created</c> v1 and
    /// <c>audit.audit_requested</c> v1 for the W01 contracts; the consumers are B01's <c>billing.trial-provisioning</c> of
    /// <c>workspace_created</c> and U01's <c>audit.recorder</c> of the audit intent, and the payloads round-trip through the outbox's
    /// own serializer options with the field names the contracts pin (a legacy emission keeps exactly the six v1 names: U01 EV-1).
    /// </summary>
    [Fact]
    public async Task C2_both_hosts_register_the_exact_W01_event_contracts_the_B01_trial_consumer_and_the_U01_audit_recorder()
    {
        var api = await _kit.StartAsync();
        AssertContracts(api.Services.GetRequiredService<IntegrationEventRegistry>());

        using var worker = WorkerHost.CreateBuilder(DevelopmentArgs).Build();
        AssertContracts(worker.Services.GetRequiredService<IntegrationEventRegistry>());

        var created = new WorkspaceCreated(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UnixEpoch.AddDays(20_000));
        var audit = new AuditRequested(AuditRequested.WorkspaceCreatedAction, created.WorkspaceId, created.OwnerUserId, "workspace", created.WorkspaceId, created.OccurredAt);
        var options = IntegrationEventServiceCollectionExtensions.PayloadJson;
        Assert.Equal(["workspaceId", "ownerUserId", "occurredAt"], Names(JsonSerializer.SerializeToElement(created, options)));
        Assert.Equal(["action", "workspaceId", "actorUserId", "resourceType", "resourceId", "occurredAt"], Names(JsonSerializer.SerializeToElement(audit, options)));
        Assert.Equal(created, JsonSerializer.Deserialize<WorkspaceCreated>(JsonSerializer.Serialize(created, options), options));
        Assert.Equal(audit, JsonSerializer.Deserialize<AuditRequested>(JsonSerializer.Serialize(audit, options), options));

        // Exactly these two contracts in the W01-owned namespaces, in both hosts: no other workspace or audit event exists.
        foreach (var services in new[] { api.Services, worker.Services })
        {
            Assert.Equal(["audit.audit_requested|1", "workspaces.workspace_created|1"], services.GetServices<EventRegistration>()
                .Where(static e => e.Name.StartsWith("workspaces.", StringComparison.Ordinal) || e.Name.StartsWith("audit.", StringComparison.Ordinal))
                .Select(static e => $"{e.Name}|{e.SchemaVersion}").Order(StringComparer.Ordinal));
        }

        static void AssertContracts(IntegrationEventRegistry registry)
        {
            var workspaceCreated = registry.For(typeof(WorkspaceCreated));
            Assert.Equal(("workspaces.workspace_created", 1), (workspaceCreated.Name, workspaceCreated.SchemaVersion));
            var auditRequested = registry.For(typeof(AuditRequested));
            Assert.Equal(("audit.audit_requested", 1), (auditRequested.Name, auditRequested.SchemaVersion));
            Assert.Equal(["billing.trial-provisioning"], registry.ConsumersOf(workspaceCreated.Name).Select(static c => c.Consumer));
            Assert.Equal(["audit.recorder"], registry.ConsumersOf(auditRequested.Name).Select(static c => c.Consumer));
        }

        static List<string> Names(JsonElement element) => [.. element.EnumerateObject().Select(static p => p.Name)];
    }

    /// <summary>
    /// C3 (D-18, U01 AT-1): creation writes the audit intent atomically with the workspace; the real Worker's F04 publish step
    /// processes both events: each becomes <c>published</c> with its one publish job succeeded and exactly one delivery and inbox
    /// row (B01's trial consumer and U01's <c>audit.recorder</c>). The outbox row keeps its identity, creation time, payload and
    /// correlation, stays readable in its own workspace scope only, and no runtime role can delete or truncate the outbox. The one
    /// audit record preserves the actor, the resource, the occurrence time and the envelope correlation id.
    /// </summary>
    [Fact]
    public async Task C3_the_audit_intent_is_published_delivered_once_to_the_audit_recorder_and_stays_intact()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        using var created = await CreateAsync(owner.Browser, NewKey());
        var id = await CreatedIdAsync(created);
        const string AuditRow = """
            SELECT id::text || '|' || created_at::text || '|' || payload::text || '|' || coalesce(correlation_id::text, '') || '|' || schema_version
            FROM messaging.outbox_messages WHERE workspace_id = $1 AND event_type = 'audit.audit_requested'
            """;
        var before = await Admin.ScalarAsync<string>(_kit.Db, AuditRow, id);
        Assert.Equal($"workspace.created|{id}|{owner.UserId}|workspace|{id}|true", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT payload->>'action' || '|' || (payload->>'workspaceId') || '|' || (payload->>'actorUserId') || '|' || (payload->>'resourceType')
                   || '|' || (payload->>'resourceId') || '|' || ((payload->>'occurredAt')::timestamptz IS NOT NULL)
            FROM messaging.outbox_messages WHERE workspace_id = $1 AND event_type = 'audit.audit_requested'
            """, id));

        // The real Worker composition on the same database: its F04 orchestrator drains the publish jobs.
        using var worker = WorkerHost.CreateBuilder([.. DevelopmentArgs,
            $"--ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}", _kit.Db.RuntimeConnectionString,
            $"--ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}", _kit.Db.ControlConnectionString,
            $"--ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}", _kit.Db.SchedulerConnectionString]).Build();
        var orchestrator = worker.Services.GetRequiredService<JobOrchestrator>();
        var claimed = 0;
        for (var cycle = 0; cycle < 10; cycle++)
        {
            var report = await orchestrator.RunOnceAsync(Ct);
            claimed += report.Claimed;
            if (report.Claimed == 0)
            {
                break;
            }
        }

        Assert.Equal(4, claimed); // two publish jobs, then B01's and U01's one delivery job each
        Assert.Equal(["audit.audit_requested|published|true|1|1", "workspaces.workspace_created|published|true|1|1"], await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT m.event_type || '|' || m.status || '|' || (m.published_at IS NOT NULL)
                   || '|' || (SELECT count(*) FROM messaging.jobs j WHERE j.resource_id = m.id AND j.job_type = 'outbox.publish' AND j.status = 'succeeded')
                   || '|' || (SELECT count(*) FROM messaging.jobs j WHERE j.resource_id = m.id AND j.job_type = 'event.deliver')
            FROM messaging.outbox_messages m WHERE m.workspace_id = $1 ORDER BY m.event_type
            """, id));
        Assert.Equal(["audit.recorder|audit.audit_requested", "billing.trial-provisioning|workspaces.workspace_created"], await Admin.ColumnAsync<string>(_kit.Db,
            "SELECT i.consumer || '|' || m.event_type FROM messaging.inbox_messages i JOIN messaging.outbox_messages m ON m.id = i.message_id ORDER BY 1"));
        // The payload keeps 100 ns ticks; the stored time is truncated to microseconds, while a text cast would round: truncate first.
        Assert.Equal([$"user|{owner.UserId}|workspace.created|workspace|{id}|success||true|true|true"], await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT a.actor_type || '|' || a.actor_id || '|' || a.action_code || '|' || a.resource_type || '|' || a.resource_id || '|' || a.outcome
                   || '|' || coalesce(a.reason_code, '') || '|' || (a.source_event_id = m.id) || '|' || (a.correlation_id = m.correlation_id)
                   || '|' || (a.occurred_at = regexp_replace(m.payload->>'occurredAt', '(\.[0-9]{6})[0-9]+', '\1')::timestamptz)
            FROM audit.audit_events a JOIN messaging.outbox_messages m ON m.id = a.source_event_id WHERE a.workspace_id = $1
            """, id));
        Assert.Equal(before, await Admin.ScalarAsync<string>(_kit.Db, AuditRow, id)); // identity, time, payload, correlation unchanged

        // Readable for a future backfill in its own workspace scope only (existing tenant policy; no new privilege).
        const string ReadAudit = "SELECT count(*) FROM messaging.outbox_messages WHERE event_type = 'audit.audit_requested'";
        Assert.Equal(1L, await RoleSql.ScalarAsync(_kit.Db.RuntimeConnectionString, ReadAudit, workspace: id));
        Assert.Equal(0L, await RoleSql.ScalarAsync(_kit.Db.RuntimeConnectionString, ReadAudit, workspace: Guid.CreateVersion7()));

        // No runtime role can purge it.
        Assert.Equal(["docrelay_app|false|false", "docrelay_control|false|false", "docrelay_mailer|false|false", "docrelay_scheduler|false|false"],
            await Admin.ColumnAsync<string>(_kit.Db, """
                SELECT r || '|' || has_table_privilege(r, 'messaging.outbox_messages', 'DELETE') || '|' || has_table_privilege(r, 'messaging.outbox_messages', 'TRUNCATE')
                FROM unnest(ARRAY['docrelay_app', 'docrelay_control', 'docrelay_mailer', 'docrelay_scheduler']) AS r ORDER BY r
                """));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(*) FROM pg_class c, aclexplode(c.relacl) a
            WHERE c.oid = 'messaging.outbox_messages'::regclass AND a.privilege_type IN ('DELETE', 'TRUNCATE') AND a.grantee <> c.relowner
            """)); // nobody but the owning migrator, PUBLIC included
    }
}
