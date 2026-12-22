using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Npgsql;

namespace DocRelay.IntegrationTests.Audit;

/// <summary>
/// U01-T03 mutation denial (U01 design §1 criteria 3 and 4, §5.1, §6, §8 AP-1, AP-2, AP-3, TN-2) on PostgreSQL 17.8 with the real
/// role logins. It completes the U01-T01 tests (<c>AuditRecorderTests</c> TN-2, AP-1/AP-2, AP-3), which stay the primary evidence
/// for the table-wide statements, with the paths they do not cover: targeted and indirect writes by the runtime role (upsert,
/// MERGE, row locks, no-op updates, other scopes, no scope), the runtime role's attempts to switch a defence off, the other
/// logins, the column-level grants, malformed and empty scopes, and the guard triggers' remaining controls including
/// replication-role sessions. Append-only holds for the non-owner runtime role; the table owner and a superuser can still
/// disable or drop the triggers (shown below), so no absolute immutability is claimed. Synthetic data only.
/// </summary>
public sealed class AuditMutationDenialTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string RestrictViolation = "23001";
    private const string InsufficientPrivilege = "42501";

    private static readonly string[] Insertable =
        ["id", "workspace_id", "source_event_id", "actor_type", "actor_id", "action_code", "resource_type", "resource_id", "outcome", "reason_code", "correlation_id", "occurred_at"];

    private AuditTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Runtime => _kit.Db.RuntimeConnectionString;

    public async ValueTask InitializeAsync() => _kit = await AuditTestKit.CreateAsync(fixture, nameof(AuditMutationDenialTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    /// <summary>The kit workspace's recorded creation row (after a drain) and a snapshot of every audit row.</summary>
    private async Task<Guid> RowAsync()
    {
        await _kit.DrainAsync();
        return await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM audit.audit_events WHERE workspace_id = $1 AND action_code = 'workspace.created'", _kit.WorkspaceId);
    }

    private Task<string> SnapshotAsync() =>
        Admin.ScalarAsync<string>(_kit.Db, "SELECT coalesce(string_agg(row_to_json(a)::text, E'\\n' ORDER BY a.id), '') FROM audit.audit_events a");

    /// <summary>
    /// MD-1 (AP-1, TN-2): every runtime path that would change or remove an existing row is refused with 42501 before RLS or a
    /// trigger is consulted, in its own scope, in another workspace's scope and with no scope; the rows are unchanged.
    /// </summary>
    [Fact]
    public async Task MD_1_the_runtime_role_cannot_change_or_remove_a_row_by_any_statement_in_any_scope()
    {
        var row = await RowAsync();
        var (_, other) = await _kit.Settings.OtherWorkspaceAsync();
        await _kit.DrainAsync();
        var before = await SnapshotAsync();
        var columns = string.Join(", ", Insertable);
        var statements = new[]
        {
            "UPDATE audit.audit_events SET outcome = 'denied' WHERE id = $1",
            "UPDATE audit.audit_events SET occurred_at = occurred_at WHERE id = $1", // a no-op update too
            "UPDATE audit.audit_events SET workspace_id = workspace_id, correlation_id = gen_random_uuid() WHERE id = $1",
            "DELETE FROM audit.audit_events WHERE id = $1",
            "SELECT count(*) FROM (SELECT id FROM audit.audit_events WHERE id = $1 FOR UPDATE) locked", // a row lock needs UPDATE
            $"INSERT INTO audit.audit_events ({columns}) SELECT {columns} FROM audit.audit_events WHERE id = $1 ON CONFLICT (workspace_id, source_event_id) DO UPDATE SET outcome = 'denied'",
            "MERGE INTO audit.audit_events t USING (SELECT $1::uuid AS id) s ON t.id = s.id WHEN MATCHED THEN DELETE",
            "MERGE INTO audit.audit_events t USING (SELECT $1::uuid AS id) s ON t.id = s.id WHEN MATCHED THEN UPDATE SET outcome = 'failure'",
            "TRUNCATE ONLY audit.audit_events",
            "TRUNCATE audit.audit_events CASCADE",
        };
        foreach (var scope in new Guid?[] { _kit.WorkspaceId, other, null })
        {
            foreach (var sql in statements)
            {
                await RoleSql.AssertDeniedAsync(Runtime, sql, workspace: scope, values: sql.Contains("$1", StringComparison.Ordinal) ? [row] : []);
            }
        }

        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(1L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM audit.audit_events WHERE id = $1", workspace: _kit.WorkspaceId, values: [row]));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM audit.audit_events WHERE id = $1", workspace: other, values: [row]));
    }

    /// <summary>
    /// MD-2: the runtime role cannot switch a defence off: no trigger, policy, RLS, ownership, grant, guard-function, role or
    /// replication-role change. Each attempt is refused (42501) and the catalog is unchanged afterwards.
    /// </summary>
    [Fact]
    public async Task MD_2_the_runtime_role_cannot_disable_triggers_policies_or_grants_or_assume_another_role()
    {
        await RowAsync();
        var catalog = await DefencesAsync();
        foreach (var sql in new[]
        {
            "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_update_delete",
            "ALTER TABLE audit.audit_events DISABLE TRIGGER ALL",
            "DROP TRIGGER audit_events_no_truncate ON audit.audit_events",
            "ALTER TABLE audit.audit_events NO FORCE ROW LEVEL SECURITY",
            "ALTER TABLE audit.audit_events DISABLE ROW LEVEL SECURITY",
            "DROP POLICY tenant_scope ON audit.audit_events",
            "CREATE POLICY open_read ON audit.audit_events USING (true)",
            "ALTER POLICY tenant_scope ON audit.audit_events USING (true)",
            "ALTER TABLE audit.audit_events OWNER TO docrelay_app",
            "CREATE OR REPLACE FUNCTION audit.audit_events_append_only() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$",
            "DROP FUNCTION audit.audit_events_append_only() CASCADE",
            "SET ROLE docrelay_migrator",
            "SET session_replication_role = replica",
        })
        {
            await RoleSql.AssertDeniedAsync(Runtime, sql, workspace: _kit.WorkspaceId);
        }

        // A self-grant: refused, or at most a "no privileges were granted" warning; either way nothing is granted.
        try
        {
            await RoleSql.ExecAsync(Runtime, "GRANT UPDATE, DELETE, TRUNCATE ON audit.audit_events TO docrelay_app", workspace: _kit.WorkspaceId);
        }
        catch (PostgresException error)
        {
            Assert.Equal(InsufficientPrivilege, error.SqlState);
        }

        Assert.Equal(catalog, await DefencesAsync());
    }

    /// <summary>
    /// MD-3 (AP-1, AP-2 catalog): <c>docrelay_app</c> may insert exactly the twelve listed columns (never <c>created_at</c>) and
    /// update or reference none; no other runtime login and not PUBLIC holds any privilege on the table; each other login's
    /// read and write attempts are refused.
    /// </summary>
    [Fact]
    public async Task MD_3_only_the_runtime_role_holds_privileges_and_only_select_and_the_listed_insert_columns()
    {
        await RowAsync();
        var expected = string.Join(',', Insertable.Append("created_at").Select(c => $"{c}:select={true}:insert={Insertable.Contains(c)}:update=False:references=False"))
            .Replace("True", "true", StringComparison.Ordinal).Replace("False", "false", StringComparison.Ordinal);
        Assert.Equal(expected, await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT string_agg(a.attname || ':select=' || has_column_privilege('docrelay_app', a.attrelid, a.attnum, 'SELECT')
                   || ':insert=' || has_column_privilege('docrelay_app', a.attrelid, a.attnum, 'INSERT')
                   || ':update=' || has_column_privilege('docrelay_app', a.attrelid, a.attnum, 'UPDATE')
                   || ':references=' || has_column_privilege('docrelay_app', a.attrelid, a.attnum, 'REFERENCES'), ',' ORDER BY a.attnum)
            FROM pg_attribute a WHERE a.attrelid = 'audit.audit_events'::regclass AND a.attnum > 0 AND NOT a.attisdropped
            """));
        Assert.Equal("false|false|false", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT has_table_privilege('docrelay_app', 'audit.audit_events', 'DELETE') || '|' || has_table_privilege('docrelay_app', 'audit.audit_events', 'TRUNCATE')
                   || '|' || has_table_privilege('docrelay_app', 'audit.audit_events', 'TRIGGER')
            """));

        foreach (var role in new[] { DatabaseRoles.Scheduler, DatabaseRoles.Control, DatabaseRoles.Mailer, "public" })
        {
            Assert.Equal($"{role}:false|false", await Admin.ScalarAsync<string>(_kit.Db, """
                SELECT $1 || ':' || has_any_column_privilege($1, 'audit.audit_events', 'SELECT, INSERT, UPDATE, REFERENCES')
                       || '|' || has_table_privilege($1, 'audit.audit_events', 'DELETE, TRUNCATE, TRIGGER')
                """, role));
        }

        foreach (var login in new[] { _kit.Db.SchedulerConnectionString, _kit.Db.ControlConnectionString, _kit.Db.MailerConnectionString })
        {
            foreach (var sql in new[]
            {
                "SELECT count(*) FROM audit.audit_events",
                "INSERT INTO audit.audit_events (id) VALUES (gen_random_uuid())",
                "UPDATE audit.audit_events SET outcome = 'denied'",
                "DELETE FROM audit.audit_events",
                "TRUNCATE audit.audit_events",
            })
            {
                // Refused on the audit objects themselves (the schema or the table), not at connection time.
                var denied = await RoleSql.DeniedAsync(login, sql, workspace: _kit.WorkspaceId);
                Assert.Contains("audit", denied.MessageText, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// MD-4 (TN-2, criterion 4): a runtime write with no scope, an empty scope or another workspace's scope is refused by the
    /// policy's WITH CHECK; a malformed scope fails with an error; nothing is written in any case. Control: its own scope writes.
    /// </summary>
    [Fact]
    public async Task MD_4_a_runtime_insert_without_the_rows_workspace_scope_fails_closed()
    {
        await RowAsync();
        var (_, other) = await _kit.Settings.OtherWorkspaceAsync();
        await _kit.DrainAsync();
        var before = await _kit.AuditCountAsync();
        const string Insert = """
            INSERT INTO audit.audit_events (id, workspace_id, source_event_id, actor_type, actor_id, action_code, resource_type, resource_id, outcome, correlation_id, occurred_at)
            VALUES ($2, $1, $2, 'user', $2, 'workspace.updated', 'workspace', $1, 'success', $2, now())
            """;
        foreach (var scope in new Guid?[] { null, other })
        {
            var refused = await RoleSql.DeniedAsync(Runtime, Insert, workspace: scope, values: [_kit.WorkspaceId, Guid.CreateVersion7()]);
            Assert.Contains("row-level security", refused.MessageText, StringComparison.Ordinal);
        }

        // A malformed scope value: the policy's cast fails, so the statement fails (it never falls back to "no filter").
        foreach (var sql in new[] { Insert, "SELECT count(*) FROM audit.audit_events" })
        {
            await using var connection = new NpgsqlConnection(Runtime);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var set = new NpgsqlCommand("SELECT set_config('app.workspace_id', 'not-a-workspace', true)", connection, transaction))
            {
                await set.ExecuteNonQueryAsync(Ct);
            }

            object[] values = sql == Insert ? [_kit.WorkspaceId, Guid.CreateVersion7()] : [];
            var malformed = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.RunOnAsync(connection, transaction, sql, values));
            Assert.Equal(PostgresErrorCodes.InvalidTextRepresentation, malformed.SqlState);
        }

        Assert.Equal(before, await _kit.AuditCountAsync());
        Assert.Equal(1L, await RoleSql.ExecAsync(Runtime, Insert, workspace: _kit.WorkspaceId, rollback: true, values: [_kit.WorkspaceId, Guid.CreateVersion7()])); // control
    }

    /// <summary>
    /// MD-5 (AP-3 completion): the owner's DELETE and TRUNCATE succeed only once their trigger is disabled (the controls U01-T01
    /// showed for UPDATE only); an owner session scoped to another workspace reaches none of the rows; the triggers are
    /// <c>ENABLE ALWAYS</c>, so even a superuser session in <c>session_replication_role = replica</c> is refused. The owner and
    /// a superuser can still disable or drop them: defence in depth, not immutability. Every change here is rolled back.
    /// </summary>
    [Fact]
    public async Task MD_5_the_guard_triggers_fire_for_owner_and_replica_sessions_and_only_disabling_them_lets_dml_through()
    {
        var row = await RowAsync();
        var (_, other) = await _kit.Settings.OtherWorkspaceAsync();
        await _kit.DrainAsync();
        var before = await SnapshotAsync();

        Assert.Equal(RestrictViolation, (await RefusedAsync(_kit.Db.MigratorConnectionString, "UPDATE audit.audit_events SET outcome = outcome WHERE id = $1", _kit.WorkspaceId, row)).SqlState);
        Assert.Equal(RestrictViolation, (await RefusedAsync(_kit.Db.MigratorConnectionString, "DELETE FROM audit.audit_events WHERE id = $1", _kit.WorkspaceId, row)).SqlState);
        Assert.Equal(0, await AffectedAsync(_kit.Db.MigratorConnectionString, "DELETE FROM audit.audit_events WHERE id = $1", other, row,
            before: "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_update_delete")); // the owner is under FORCE RLS
        Assert.Equal(1, await AffectedAsync(_kit.Db.MigratorConnectionString, "DELETE FROM audit.audit_events WHERE id = $1", _kit.WorkspaceId, row,
            before: "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_update_delete")); // control: the row trigger refused DELETE
        Assert.Null(await Record.ExceptionAsync(() => AffectedAsync(_kit.Db.MigratorConnectionString, "TRUNCATE audit.audit_events", null, null,
            before: "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_truncate"))); // control: the statement trigger refused TRUNCATE

        // ENABLE ALWAYS: a replication-role session (superuser only) still fires both triggers.
        const string Replica = "SET LOCAL session_replication_role = replica";
        Assert.Equal(RestrictViolation, (await RefusedAsync(_kit.Db.AdminConnectionString, "UPDATE audit.audit_events SET outcome = 'denied' WHERE id = $1", null, row, Replica)).SqlState);
        Assert.Equal(RestrictViolation, (await RefusedAsync(_kit.Db.AdminConnectionString, "DELETE FROM audit.audit_events WHERE id = $1", null, row, Replica)).SqlState);
        Assert.Equal(RestrictViolation, (await RefusedAsync(_kit.Db.AdminConnectionString, "TRUNCATE audit.audit_events", null, null, Replica)).SqlState);

        Assert.Equal(before, await SnapshotAsync());
    }

    private static async Task<PostgresException> RefusedAsync(string login, string sql, Guid? scope, Guid? row, string? before = null)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        if (before is not null)
        {
            await RoleSql.RunOnAsync(connection, transaction, before, []);
        }

        await RoleSql.SetOnAsync(connection, transaction, null, scope);
        var error = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.RunOnAsync(connection, transaction, sql, row is { } id ? [id] : []));
        await transaction.RollbackAsync(Ct);
        return error;
    }

    private static async Task<int> AffectedAsync(string login, string sql, Guid? scope, Guid? row, string before)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await RoleSql.RunOnAsync(connection, transaction, before, []);
        await RoleSql.SetOnAsync(connection, transaction, null, scope);
        var affected = await RoleSql.RunOnAsync(connection, transaction, sql, row is { } id ? [id] : []);
        await transaction.RollbackAsync(Ct);
        return affected;
    }

    /// <summary>The table's defences as the catalog records them: owner, RLS flags, policies, triggers with their enabled state, grants.</summary>
    private Task<string> DefencesAsync() => Admin.ScalarAsync<string>(_kit.Db, """
        SELECT pg_get_userbyid(c.relowner) || '|' || c.relrowsecurity || '|' || c.relforcerowsecurity
               || '|' || (SELECT string_agg(p.polname || ':' || pg_get_expr(p.polqual, p.polrelid), ',' ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
               || '|' || (SELECT string_agg(t.tgname || ':' || t.tgenabled::text, ',' ORDER BY t.tgname) FROM pg_trigger t WHERE t.tgrelid = c.oid AND NOT t.tgisinternal)
               || '|' || coalesce(array_to_string(c.relacl, ','), '')
               || '|' || (SELECT md5(prosrc) FROM pg_proc WHERE oid = 'audit.audit_events_append_only'::regproc)
        FROM pg_class c WHERE c.oid = 'audit.audit_events'::regclass
        """);
}
