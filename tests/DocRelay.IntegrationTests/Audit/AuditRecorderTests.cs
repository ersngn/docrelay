using System.Net;
using DocRelay.Audit.Application;
using DocRelay.Audit.Contracts;
using DocRelay.Audit.Domain;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DocRelay.IntegrationTests.Audit;

/// <summary>
/// U01-T01 recorder and table (design §5.1–§5.3; test matrix §8 rows AT, EX, TN, AP, AL, EV) on real PostgreSQL 17.8 with the real
/// role logins: the real Worker delivery path, direct consumer calls in a tenant unit of work for redelivery, concurrency and
/// faults, and the role-level privilege checks. Synthetic data only.
/// </summary>
public sealed class AuditRecorderTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string RestrictViolation = "23001";
    private AuditTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await AuditTestKit.CreateAsync(fixture, nameof(AuditRecorderTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private string Runtime => _kit.Db.RuntimeConnectionString;

    /// <summary>
    /// AT-1 (criterion 1): a W02 rename through the API, delivered by the real Worker: exactly one row whose source event is the
    /// outbox id, whose correlation id is the outbox column's, whose occurrence time is the payload's (not the row's creation time),
    /// with the original actor and resource; <c>listActivity</c> returns it with the same values.
    /// </summary>
    [Fact]
    public async Task AT_1_a_W02_update_is_recorded_once_with_the_original_actor_resource_time_and_correlation()
    {
        var tag = await _kit.Settings.TagAsync(_kit.Owner.Browser);
        using (var patch = await _kit.Settings.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Synthetic Renamed" }, tag))
        {
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        }

        await _kit.DrainAsync();
        // The payload keeps 100 ns ticks; the stored time is truncated to microseconds, while a text cast would round: truncate first.
        var expected = await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT 'user|' || (payload->>'actorUserId') || '|workspace.updated|workspace|' || (payload->>'resourceId') || '|success||' || id || '|' || correlation_id
                   || '|' || to_char(regexp_replace(payload->>'occurredAt', '(\.[0-9]{6})[0-9]+', '\1')::timestamptz AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US')
            FROM messaging.outbox_messages WHERE workspace_id = $1 AND event_type = 'audit.audit_requested' AND payload->>'action' = 'workspace.updated'
            """, _kit.WorkspaceId);
        Assert.Contains($"user|{_kit.Owner.UserId}|workspace.updated|workspace|{_kit.WorkspaceId}|", expected, StringComparison.Ordinal);
        Assert.Single(await _kit.RowsAsync(_kit.WorkspaceId), expected);
        Assert.True(await Admin.ScalarAsync<bool>(_kit.Db, """
            SELECT a.occurred_at <> a.created_at AND a.correlation_id <> a.source_event_id
            FROM audit.audit_events a WHERE a.workspace_id = $1 AND a.action_code = 'workspace.updated'
            """, _kit.WorkspaceId));

        using var list = await _kit.ListAsync(_kit.Owner.Browser, "?action=workspace.updated");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var item = Assert.Single((await WorkspaceTestKit.JsonAsync(list)).GetProperty("items").EnumerateArray());
        var row = expected.Split('|');
        Assert.Equal(row[8], item.GetProperty("correlationId").GetString());
        Assert.Equal(_kit.Owner.UserId, item.GetProperty("actorId").GetGuid());
        Assert.Equal("success", item.GetProperty("outcome").GetString());
        Assert.Equal(_kit.WorkspaceId, item.GetProperty("resourceId").GetGuid());
    }

    /// <summary>AT-2: an outbox write staged in a unit of work that rolls back leaves no outbox row and so no audit row.</summary>
    [Fact]
    public async Task AT_2_a_rolled_back_command_leaves_no_outbox_row_and_no_audit_row()
    {
        await _kit.DrainAsync(); // the W01 creation's own events
        var before = await _kit.AuditCountAsync();
        using (var scope = _kit.Host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_kit.WorkspaceId);
            var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
            await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
            {
                await outbox.EnqueueAsync(AuditTestKit.Event(_kit.WorkspaceId), new IntegrationEventMetadata(_kit.WorkspaceId, 1, Guid.CreateVersion7()), ct);
                Result<bool> staged = true;
                return TransactionOutcome.Rollback(staged);
            }, Ct);
        }

        Assert.Equal(0, await _kit.DrainAsync());
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db,
            "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1 AND event_type = 'audit.audit_requested'", _kit.WorkspaceId));
        Assert.Equal(before, await _kit.AuditCountAsync());
    }

    /// <summary>EX-1: the same source event recorded again (redelivery, a lease takeover, a second job) adds no row.</summary>
    [Fact]
    public async Task EX_1_one_source_event_yields_one_row()
    {
        var (eventId, correlation) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var payload = AuditTestKit.Event(_kit.WorkspaceId);
        for (var i = 0; i < 3; i++)
        {
            Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, payload, eventId, correlation)).IsSuccess);
        }

        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE source_event_id = $1", eventId));
    }

    /// <summary>
    /// EX-2: two concurrent deliveries of one event. D1 appends and holds its transaction; D2 appends and waits on the unique source
    /// key (pg_locks); D1 commits; D2's <c>ON CONFLICT DO NOTHING</c> completes without an error. One row, no failure.
    /// </summary>
    [Fact]
    public async Task EX_2_concurrent_deliveries_of_one_event_write_one_row_without_an_error()
    {
        var (eventId, correlation) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var payload = AuditTestKit.Event(_kit.WorkspaceId);
        Task<Result<bool>>? second = null;
        var first = await _kit.DeliverAsync(_kit.WorkspaceId, payload, eventId, correlation, beforeCommit: async () =>
        {
            second = _kit.DeliverAsync(_kit.WorkspaceId, payload, eventId, correlation);
            await _kit.Settings.Workspaces.WaitForLockWaitersAsync("transactionid", 1, DocRelay.BuildingBlocks.Infrastructure.Persistence.DatabaseRoles.Runtime);
        });
        Assert.True(first.IsSuccess);
        Assert.True((await second!).IsSuccess);
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE source_event_id = $1", eventId));
    }

    /// <summary>EX-3: the effect is part of the delivery's transaction: rolled back after the effect, nothing stays; redelivery writes one.</summary>
    [Fact]
    public async Task EX_3_the_audit_row_commits_or_rolls_back_with_the_delivery()
    {
        var (eventId, correlation) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var payload = AuditTestKit.Event(_kit.WorkspaceId);
        Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, payload, eventId, correlation, rollback: true)).IsSuccess);
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE source_event_id = $1", eventId));

        Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, payload, eventId, correlation)).IsSuccess);
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE source_event_id = $1", eventId));
    }

    /// <summary>
    /// EX-5 (security review m-4): a row already holding a source event id but differing from the event (written by anything
    /// but the recorder, e.g. a forged row inserted by the runtime role) makes the delivery fail instead of acknowledging the
    /// event; the identical row of a redelivery is accepted. Negative control: the comparison removed.
    /// </summary>
    [Fact]
    public async Task EX_5_a_different_row_under_the_source_event_id_is_refused()
    {
        var (eventId, correlation) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var payload = AuditTestKit.Event(_kit.WorkspaceId, _kit.Owner.UserId);
        await RoleSql.ExecAsync(Runtime, """
            INSERT INTO audit.audit_events (id, workspace_id, source_event_id, actor_type, actor_id, action_code, resource_type, resource_id, outcome, correlation_id, occurred_at)
            VALUES ($1, $2, $3, 'user', $4, 'workspace.updated', 'workspace', $2, 'success', $5, $6)
            """, workspace: _kit.WorkspaceId, values: [Guid.CreateVersion7(), _kit.WorkspaceId, eventId, Guid.CreateVersion7(), correlation, payload.OccurredAt]);

        var refused = await _kit.DeliverAsync(_kit.WorkspaceId, payload, eventId, correlation);
        Assert.False(refused.IsSuccess);
        Assert.Equal(ErrorCodes.DomainValidationFailed, refused.Error.Code);

        var other = Guid.CreateVersion7();
        Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, payload, other, correlation)).IsSuccess);
        Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, payload, other, correlation)).IsSuccess); // the identical redelivery
    }

    /// <summary>EX-4: the store fails closed without an active unit of work (and without a scope); nothing is written.</summary>
    [Fact]
    public async Task EX_4_the_store_refuses_without_a_unit_of_work()
    {
        var before = await _kit.AuditCountAsync();
        using var scope = _kit.Host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditEventStore>();
        var record = new AuditEventRecord(Guid.CreateVersion7(), AuditActorTypes.User, Guid.CreateVersion7(), "workspace.updated", "workspace",
            _kit.WorkspaceId, AuditOutcomes.Success, null, Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(record, Ct));
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_kit.WorkspaceId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(record, Ct));
        Assert.Equal(before, await _kit.AuditCountAsync());
    }

    /// <summary>TN-1, AL-1, EV-3, EV-4, EV-5, AL-3 through the consumer: each refusal writes nothing and fails the delivery.</summary>
    [Fact]
    public async Task TN_1_AL_1_EV_3_to_5_refused_events_write_nothing()
    {
        var before = await _kit.AuditCountAsync();
        var other = Guid.CreateVersion7();
        var refused = new (AuditRequested Payload, int Version)[]
        {
            (AuditTestKit.Event(_kit.WorkspaceId, payloadWorkspace: other), 1), // TN-1
            (AuditTestKit.Event(_kit.WorkspaceId, action: "workspace.deleted"), 1), // AL-1 unknown action
            (AuditTestKit.Event(_kit.WorkspaceId, resourceType: "contact"), 1), // AL-1 wrong resource type
            (AuditTestKit.Event(_kit.WorkspaceId, outcome: "Success"), 1), // EV-3
            (AuditTestKit.Event(_kit.WorkspaceId, outcome: "denied"), 1), // EV-3 not allowed for the action
            (AuditTestKit.Event(_kit.WorkspaceId, reason: "anything"), 1), // EV-4
            (AuditTestKit.Event(_kit.WorkspaceId), 2), // EV-5 / TN-3
            (AuditTestKit.Event(_kit.WorkspaceId), 0),
        };
        foreach (var (payload, version) in refused)
        {
            var result = await _kit.DeliverAsync(_kit.WorkspaceId, payload, schemaVersion: version);
            Assert.False(result.IsSuccess);
            Assert.Equal(ErrorCodes.DomainValidationFailed, result.Error.Code);
        }

        Assert.Equal(before, await _kit.AuditCountAsync());
    }

    /// <summary>
    /// AL-2: a test host whose catalog adds a non-legacy action with <c>denied</c> and one reason (never the production catalog):
    /// the row and <c>listActivity</c> show <c>denied</c> with its reason; the same action without an outcome is refused (EV-2).
    /// </summary>
    [Fact]
    public async Task AL_2_EV_2_an_explicit_denied_outcome_is_recorded_and_listed_and_a_missing_one_is_refused()
    {
        var catalog = new AuditCatalog([.. AuditCatalog.LegacyRules(),
            new AuditActionRule("probe.checked", "probe", Legacy: false, new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                [AuditOutcomes.Denied] = new HashSet<string>(StringComparer.Ordinal) { "probe_not_permitted" },
            })]);
        var host = await _kit.Settings.Workspaces.StartAsync(afterComposition: services => services.Replace(ServiceDescriptor.Singleton(catalog)),
            durableIdempotency: true);
        var probe = new AuditRequested("probe.checked", _kit.WorkspaceId, _kit.Owner.UserId, "probe", Guid.CreateVersion7(), DateTimeOffset.UtcNow,
            AuditOutcomes.Denied, "probe_not_permitted");
        Assert.True((await _kit.DeliverAsync(_kit.WorkspaceId, probe, host: host)).IsSuccess);
        Assert.False((await _kit.DeliverAsync(_kit.WorkspaceId, probe with { Outcome = null, ReasonCode = null }, host: host)).IsSuccess);

        using var list = await _kit.ListAsync(_kit.Owner.Browser, "?action=probe.checked");
        var item = Assert.Single((await WorkspaceTestKit.JsonAsync(list)).GetProperty("items").EnumerateArray());
        Assert.Equal("denied", item.GetProperty("outcome").GetString());
        Assert.Equal("probe_not_permitted", item.GetProperty("reasonCode").GetString());
    }

    /// <summary>
    /// EV-1 and EV-6 through the real Worker: each of the 14 legacy codes stored as a pre-U01 producer stored it (six properties, no
    /// outcome or reason) is recorded as success with its original values; a payload carrying an extra <c>correlationId</c> is
    /// recorded with the envelope's correlation id and the extra property is ignored.
    /// </summary>
    [Fact]
    public async Task EV_1_EV_6_stored_v1_payloads_are_recorded_with_their_original_values_and_the_envelope_correlation()
    {
        var legacy = new (string Action, string ResourceType)[]
        {
            ("workspace.created", "workspace"), ("workspace.updated", "workspace"), ("workspace.settings_updated", "workspace_settings"),
            ("contact.created", "contact"), ("contact.updated", "contact"), ("contact.archived", "contact"), ("contact.restored", "contact"),
            ("template.created", "template"), ("template.metadata_updated", "template"), ("template.archived", "template"),
            ("template.duplicated", "template"), ("template.draft_created", "template-version"), ("template.fields_replaced", "template-version"),
            ("template.published", "template-version"),
        };
        await _kit.DrainAsync();
        var expected = new List<string>();
        var at = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        foreach (var (action, resourceType) in legacy)
        {
            var (actor, resource, correlation) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            at = at.AddMinutes(1);
            var id = await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload(action, _kit.WorkspaceId, actor, resourceType, resource, at), correlation: correlation);
            expected.Add($"user|{actor}|{action}|{resourceType}|{resource}|success||{id}|{correlation}|{at.UtcDateTime:yyyy-MM-ddTHH:mm:ss}.000000");
        }

        var spoofed = Guid.CreateVersion7();
        var envelope = Guid.CreateVersion7();
        at = at.AddMinutes(1);
        var actorX = Guid.CreateVersion7();
        var extra = AuditTestKit.LegacyPayload("workspace.updated", _kit.WorkspaceId, actorX, "workspace", _kit.WorkspaceId, at).TrimEnd('}')
            + $",\"correlationId\":\"{spoofed}\",\"unknown\":\"ignored\"}}";
        var extraId = await _kit.OutboxAsync(_kit.WorkspaceId, extra, correlation: envelope);
        expected.Add($"user|{actorX}|workspace.updated|workspace|{_kit.WorkspaceId}|success||{extraId}|{envelope}|{at.UtcDateTime:yyyy-MM-ddTHH:mm:ss}.000000");

        await _kit.CatchUpAndDrainAsync();
        var rows = await _kit.RowsAsync(_kit.WorkspaceId);
        Assert.All(expected, e => Assert.Contains(e, rows));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE correlation_id = $1", spoofed));
    }

    /// <summary>
    /// Occurrence-time precision (main run 50887941993): a stored payload whose time has a non-zero seventh fractional digit that a
    /// PostgreSQL text cast rounds upward (one case across a second boundary), delivered by the real Worker. The audit time is the
    /// payload time truncated to the microsecond; it differs from the rounded cast (the comparison C3 and AT-1 used before) and
    /// equals the payload time normalized to six fractional digits exactly.
    /// </summary>
    [Theory]
    [InlineData(1_234_567L, "2026-11-01T08:00:00.1234567+00:00", "2026-11-01 08:00:00.123457", "2026-11-01 08:00:00.123456")]
    [InlineData(9_999_999L, "2026-11-01T08:00:00.9999999+00:00", "2026-11-01 08:00:01.000000", "2026-11-01 08:00:00.999999")]
    public async Task A_sub_microsecond_occurrence_time_is_stored_truncated_and_equals_the_normalized_payload_time(
        long ticks, string payloadText, string roundedCast, string stored)
    {
        await _kit.DrainAsync();
        var at = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero).AddTicks(ticks);
        var id = await _kit.OutboxAsync(_kit.WorkspaceId,
            AuditTestKit.LegacyPayload("workspace.updated", _kit.WorkspaceId, Guid.CreateVersion7(), "workspace", _kit.WorkspaceId, at));

        await _kit.CatchUpAndDrainAsync();

        Assert.Equal($"{payloadText}|{roundedCast}|{stored}|false|true", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT (m.payload->>'occurredAt')
                   || '|' || to_char((m.payload->>'occurredAt')::timestamptz AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US')
                   || '|' || to_char(a.occurred_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.US')
                   || '|' || (a.occurred_at = (m.payload->>'occurredAt')::timestamptz)
                   || '|' || (a.occurred_at = regexp_replace(m.payload->>'occurredAt', '(\.[0-9]{6})[0-9]+', '\1')::timestamptz)
            FROM audit.audit_events a JOIN messaging.outbox_messages m ON m.id = a.source_event_id WHERE a.source_event_id = $1
            """, id));
    }

    /// <summary>TN-3 / EV-5 through the real Worker: a stored row with schema version 2 or 0 dead-letters; no audit row.</summary>
    [Fact]
    public async Task TN_3_EV_5_unsupported_stored_versions_dead_letter_without_a_row()
    {
        await _kit.DrainAsync();
        var before = await _kit.AuditCountAsync();
        var v2 = await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload(_kit.WorkspaceId), schemaVersion: 2);
        var v0 = await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload(_kit.WorkspaceId), schemaVersion: 0);
        var unreadable = await _kit.OutboxAsync(_kit.WorkspaceId, """{"action":{"v2":true},"workspaceId":7}""", schemaVersion: 2);

        await _kit.CatchUpAndDrainAsync(maxAttempts: 1);
        foreach (var id in new[] { v2, v0, unreadable })
        {
            Assert.Equal(["dead"], await _kit.DeliveryStatusAsync(id));
        }

        Assert.Equal(before, await _kit.AuditCountAsync());
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(DISTINCT last_error_code) FROM messaging.jobs WHERE job_type = 'event.deliver' AND resource_id = ANY ($1)
            """, new[] { v2, v0, unreadable })); // the same redacted code for every refusal
    }

    /// <summary>TN-2: the runtime role sees and writes only its entered workspace; with no scope it sees nothing.</summary>
    [Fact]
    public async Task TN_2_rls_scopes_the_audit_table_to_the_entered_workspace()
    {
        await _kit.DrainAsync();
        var (_, other) = await _kit.Settings.OtherWorkspaceAsync();
        await _kit.DrainAsync();
        const string Count = "SELECT count(*) FROM audit.audit_events";
        Assert.Equal(1L, await RoleSql.ScalarAsync(Runtime, Count, workspace: _kit.WorkspaceId));
        Assert.Equal(1L, await RoleSql.ScalarAsync(Runtime, Count + " WHERE workspace_id = $1", workspace: _kit.WorkspaceId, values: [_kit.WorkspaceId]));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, Count + " WHERE workspace_id = $1", workspace: _kit.WorkspaceId, values: [other]));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, Count));

        var insert = """
            INSERT INTO audit.audit_events (id, workspace_id, source_event_id, actor_type, actor_id, action_code, resource_type, resource_id, outcome, correlation_id, occurred_at)
            VALUES ($1, $2, $3, 'user', $3, 'workspace.updated', 'workspace', $2, 'success', $3, now())
            """;
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            RoleSql.ExecAsync(Runtime, insert, workspace: _kit.WorkspaceId, rollback: true, values: [Guid.CreateVersion7(), other, Guid.CreateVersion7()]));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState); // WITH CHECK: row-level security
        Assert.Contains("row-level security", error.MessageText, StringComparison.Ordinal);
        Assert.Equal(1L, await RoleSql.ExecAsync(Runtime, insert, workspace: _kit.WorkspaceId, rollback: true,
            values: [Guid.CreateVersion7(), _kit.WorkspaceId, Guid.CreateVersion7()])); // control: its own workspace
    }

    /// <summary>
    /// AP-1, AP-2: the runtime role cannot UPDATE, DELETE or TRUNCATE audit rows or insert <c>created_at</c> (42501, before any
    /// trigger); the catalog shows no such privilege, no ownership and no membership (pinned by the Audit catalog expectation).
    /// </summary>
    [Fact]
    public async Task AP_1_AP_2_the_runtime_role_can_only_select_and_insert_its_columns()
    {
        await _kit.DrainAsync();
        foreach (var sql in new[]
        {
            "UPDATE audit.audit_events SET outcome = 'denied'",
            "DELETE FROM audit.audit_events",
            "TRUNCATE audit.audit_events",
            """
            INSERT INTO audit.audit_events (id, workspace_id, source_event_id, actor_type, action_code, resource_type, outcome, correlation_id, occurred_at, created_at)
            VALUES (gen_random_uuid(), $1, gen_random_uuid(), 'user', 'workspace.updated', 'workspace', 'success', gen_random_uuid(), now(), now())
            """,
        })
        {
            await RoleSql.AssertDeniedAsync(Runtime, sql, workspace: _kit.WorkspaceId, values: sql.Contains("$1", StringComparison.Ordinal) ? [_kit.WorkspaceId] : []);
        }

        Assert.Equal("false|false|false|false|false|", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT has_table_privilege('docrelay_app', 'audit.audit_events', 'UPDATE') || '|' || has_table_privilege('docrelay_app', 'audit.audit_events', 'DELETE')
                   || '|' || has_table_privilege('docrelay_app', 'audit.audit_events', 'TRUNCATE')
                   || '|' || has_column_privilege('docrelay_app', 'audit.audit_events', 'created_at', 'INSERT')
                   || '|' || (pg_get_userbyid(c.relowner) = 'docrelay_app')
                   || '|' || coalesce((SELECT string_agg(m.roleid::regrole::text, ',') FROM pg_auth_members m WHERE m.member = 'docrelay_app'::regrole), '')
            FROM pg_class c WHERE c.oid = 'audit.audit_events'::regclass
            """));
    }

    /// <summary>
    /// AP-3: the owner (migrator, under FORCE RLS) with a workspace scope reaches the rows through the canonical TO PUBLIC policy,
    /// and the guard triggers refuse UPDATE and DELETE; TRUNCATE is refused by the statement trigger; without a scope the owner
    /// affects 0 rows. Negative control: with the row trigger disabled the same UPDATE affects 1 row (rolled back). Defence in
    /// depth only: absolute immutability is not claimed.
    /// </summary>
    [Fact]
    public async Task AP_3_the_guard_triggers_refuse_owner_dml_as_defence_in_depth()
    {
        await _kit.DrainAsync();
        await using var owner = new NpgsqlConnection(_kit.Db.MigratorConnectionString);
        await owner.OpenAsync(Ct);

        async Task<PostgresException> RefusedAsync(string sql, Guid? scope)
        {
            await using var transaction = await owner.BeginTransactionAsync(Ct);
            await RoleSql.SetOnAsync(owner, transaction, null, scope);
            var error = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.RunOnAsync(owner, transaction, sql, []));
            await transaction.RollbackAsync(Ct);
            return error;
        }

        async Task<int> AffectedAsync(string sql, Guid? scope, string? before = null)
        {
            await using var transaction = await owner.BeginTransactionAsync(Ct);
            if (before is not null)
            {
                await RoleSql.RunOnAsync(owner, transaction, before, []);
            }

            await RoleSql.SetOnAsync(owner, transaction, null, scope);
            var affected = await RoleSql.RunOnAsync(owner, transaction, sql, []);
            await transaction.RollbackAsync(Ct);
            return affected;
        }

        Assert.Equal(RestrictViolation, (await RefusedAsync("UPDATE audit.audit_events SET outcome = 'denied'", _kit.WorkspaceId)).SqlState);
        Assert.Equal(RestrictViolation, (await RefusedAsync("DELETE FROM audit.audit_events", _kit.WorkspaceId)).SqlState);
        Assert.Equal(RestrictViolation, (await RefusedAsync("TRUNCATE audit.audit_events", null)).SqlState);
        Assert.Equal(0, await AffectedAsync("UPDATE audit.audit_events SET outcome = 'denied'", null));
        Assert.Equal(1, await AffectedAsync("UPDATE audit.audit_events SET outcome = 'denied'", _kit.WorkspaceId,
            before: "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_update_delete"));
        Assert.Equal(1L, await _kit.AuditCountAsync());
    }
}
