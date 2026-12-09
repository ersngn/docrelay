using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Npgsql;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W01's ADR-015 §10 database tests (§10.1–§10.19, including <b>§10.11 WITH CHECK</b>), on PostgreSQL 17.8 with the real role
/// logins created by <c>bootstrap-roles.sql</c> (<c>docrelay_app</c>, <c>docrelay_control</c>, <c>docrelay_mailer</c>): no
/// superuser, no <c>SET ROLE</c>. Settings are set directly with <c>set_config</c>, bypassing the interceptors, to simulate SQL
/// injection or a stolen credential. Synthetic users A and B; A is the active owner of WA only, B of WB only. Fixture rows
/// are written through the administrator connection (test setup and inspection only).
/// </summary>
public sealed class WorkspaceDatabaseSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";
    private const string UniqueViolation = "23505";
    private IsolatedDatabase db = null!;
    private Guid _a;
    private Guid _b;
    private Guid _wa;
    private Guid _wb;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(WorkspaceDatabaseSecurityTests));
        _a = await WorkspaceFixtures.SeedUserAsync(db, "a");
        _b = await WorkspaceFixtures.SeedUserAsync(db, "b");
        _wa = await WorkspaceFixtures.SeedWorkspaceAsync(db, _a);
        _wb = await WorkspaceFixtures.SeedWorkspaceAsync(db, _b);
        await WorkspaceFixtures.SeedReservationAsync(db, _b, "b-key-0123456789abcdef", Guid.CreateVersion7(), "pending");
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    private string Control => db.ControlConnectionString;

    private string Runtime => db.RuntimeConnectionString;

    private string Mailer => db.MailerConnectionString;

    // ---------- §10.1–§10.5: the control role cannot use app.workspace_id ----------

    [Fact]
    public async Task S10_1_control_with_a_forged_workspace_B_and_user_A_sees_only_A_rows()
    {
        Assert.Equal([_wa], await RoleSql.IdsAsync(Control, "SELECT id FROM workspace.workspaces", user: _a, workspace: _wb));
        Assert.Equal([_wa], await RoleSql.IdsAsync(Control, "SELECT workspace_id FROM workspace.memberships", user: _a, workspace: _wb));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.memberships WHERE workspace_id = $1 OR user_id = $2",
            user: _a, workspace: _wb, values: [_wb, _b]));
    }

    [Fact]
    public async Task S10_2_control_with_a_forged_workspace_and_no_user_sees_nothing()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces", workspace: _wb));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.memberships", workspace: _wb));
    }

    [Theory]
    [InlineData("INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code) VALUES ('01939f00-0000-7000-8000-000000000001', 'x', 'x-' || gen_random_uuid(), 'en', 'Etc/UTC', 'US', 'USD', 'unassigned')")]
    [InlineData("UPDATE workspace.workspaces SET name = 'changed'")]
    [InlineData("DELETE FROM workspace.workspaces")]
    [InlineData("INSERT INTO workspace.memberships (id, workspace_id, user_id, role) VALUES ('01939f00-0000-7000-8000-000000000002', $1, $2, 'owner')")]
    [InlineData("UPDATE workspace.memberships SET status = 'active'")]
    [InlineData("DELETE FROM workspace.memberships")]
    [InlineData("SELECT count(billing_country) FROM workspace.workspaces")]
    [InlineData("SELECT count(time_zone) FROM workspace.workspaces")]
    [InlineData("SELECT count(can_download) FROM workspace.memberships")]
    [InlineData("SELECT count(*) FROM (SELECT * FROM workspace.workspaces) all_columns")]
    public async Task S10_3_control_cannot_write_the_registry_or_memberships_or_read_non_directory_columns(string sql)
    {
        object[] values = sql.Contains("$2", StringComparison.Ordinal) ? [_wb, _a] : [];
        await RoleSql.AssertDeniedAsync(Control, sql, user: _a, workspace: null, values);
        await RoleSql.AssertDeniedAsync(Control, sql, user: _a, workspace: _wb, values);
    }

    [Fact]
    public async Task S10_4_control_with_a_workspace_scope_is_denied_on_every_tenant_table()
    {
        var tenantTables = await Admin.ColumnAsync<string>(db, """
            SELECT n.nspname || '.' || c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'workspace_id' AND NOT a.attisdropped
            WHERE c.relkind = 'r' AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
              AND n.nspname || '.' || c.relname <> 'workspace.memberships'
            ORDER BY 1
            """);
        Assert.Contains("workspace.settings", tenantTables);
        Assert.Contains("messaging.outbox_messages", tenantTables);
        foreach (var table in tenantTables)
        {
            await RoleSql.AssertDeniedAsync(Control, $"SELECT count(*) FROM {table}", user: _a, workspace: _wa);
        }
    }

    [Fact]
    public async Task S10_5_tenant_scope_on_the_registry_and_memberships_applies_only_to_the_runtime_role()
    {
        var policies = await Admin.ColumnAsync<string>(db, """
            SELECT tablename || '|' || policyname || '|' || cmd || '|' || array_to_string(roles, ',')
            FROM pg_policies WHERE schemaname = 'workspace' AND tablename IN ('workspaces', 'memberships') ORDER BY 1
            """);
        Assert.Equal(
        [
            "memberships|membership_self|SELECT|docrelay_control",
            "memberships|tenant_scope|ALL|docrelay_app",
            "workspaces|tenant_scope|ALL|docrelay_app",
            "workspaces|workspace_member_directory|SELECT|docrelay_control",
        ], policies);
    }

    // ---------- §10.6–§10.10: user-scoped discovery ----------

    [Fact]
    public async Task S10_6_the_directory_of_A_lists_WA_only()
    {
        Assert.Equal([_wa], await RoleSql.IdsAsync(Control, """
            SELECT w.id FROM workspace.workspaces w JOIN workspace.memberships m ON m.workspace_id = w.id
            WHERE m.status = 'active'
            """, user: _a));
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("removed")]
    public async Task S10_7_a_suspended_or_removed_membership_removes_WA_from_A_directory(string status)
    {
        // The membership change is made by the runtime role in WA's scope (the W04 path), not by an administrator.
        Assert.Equal(1L, await RoleSql.ExecAsync(Runtime, "UPDATE workspace.memberships SET status = $1 WHERE user_id = $2",
            workspace: _wa, values: [status, _a]));

        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces", user: _a));
        Assert.Equal(status, await Admin.ScalarAsync<string>(db, "SELECT status FROM workspace.memberships WHERE user_id = $1", _a));
    }

    [Fact]
    public async Task S10_8_B_sees_nothing_of_A()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.memberships WHERE user_id = $1 OR workspace_id = $2",
            user: _b, values: [_a, _wa]));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces WHERE id = $1", user: _b, values: [_wa]));
        Assert.Equal([_wb], await RoleSql.IdsAsync(Control, "SELECT id FROM workspace.workspaces", user: _b));
    }

    [Fact]
    public async Task S10_9_control_without_a_user_sees_no_directory_rows()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces"));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.memberships"));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces", user: Guid.Empty));
    }

    [Fact]
    public async Task S10_10_the_directory_subquery_cannot_reveal_that_WB_exists()
    {
        Assert.Equal(1L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces", user: _a));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control,
            "SELECT count(*) FROM workspace.workspaces w WHERE EXISTS (SELECT 1 FROM workspace.memberships m WHERE m.workspace_id = $1)",
            user: _a, values: [_wb]));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.workspaces WHERE id = $1", user: _a, workspace: _wb, values: [_wb]));
    }

    // ---------- §10.11–§10.14: normal tenant runtime behaviour (F02 preserved) ----------

    [Fact]
    public async Task S10_11_runtime_in_scope_WA_sees_only_WA_registry_membership_and_settings_rows()
    {
        Assert.Equal([_wa], await RoleSql.IdsAsync(Runtime, "SELECT id FROM workspace.workspaces", workspace: _wa));
        Assert.Equal([_wa], await RoleSql.IdsAsync(Runtime, "SELECT workspace_id FROM workspace.memberships", workspace: _wa));
        Assert.Equal([_wa], await RoleSql.IdsAsync(Runtime, "SELECT workspace_id FROM workspace.settings", workspace: _wa));
    }

    /// <summary>
    /// <b>§10.11 WITH CHECK</b> (the INSERT half deferred from W00, mandatory for W01): in scope WA, a registry row for another
    /// id and membership and settings rows for WB are rejected by the policies' WITH CHECK (42501, new row violates row-level
    /// security policy), although the runtime role now holds INSERT. The positive control proves the same statements succeed
    /// inside the scope, so the rejection is the WITH CHECK and not a missing privilege.
    /// </summary>
    [Fact]
    public async Task S10_11_WITH_CHECK_runtime_inserts_outside_the_scope_are_rejected_on_the_registry_memberships_and_settings()
    {
        var other = Guid.CreateVersion7();
        await RoleSql.AssertDeniedAsync(Runtime, WorkspaceFixtures.InsertRegistry, workspace: _wa, values: [other, $"slug-{other:N}"]);
        await RoleSql.AssertDeniedAsync(Runtime, WorkspaceFixtures.InsertRegistry, workspace: _wa, values: [_wb, $"slug-{Guid.NewGuid():N}"]);
        await RoleSql.AssertDeniedAsync(Runtime, WorkspaceFixtures.InsertMembership, workspace: _wa, values: WorkspaceFixtures.Membership(_wb, _a));
        await RoleSql.AssertDeniedAsync(Runtime, WorkspaceFixtures.InsertSettings, workspace: _wa, values: WorkspaceFixtures.Settings(_wb));
        Assert.Contains("row-level security", (await RoleSql.DeniedAsync(Runtime, WorkspaceFixtures.InsertMembership, workspace: _wa, values: WorkspaceFixtures.Membership(_wb, _a))).MessageText,
            StringComparison.Ordinal);

        // Positive control in the scope (rolled back): the same privileges succeed for WA itself.
        Assert.Equal(1L, await RoleSql.ExecAsync(Runtime, WorkspaceFixtures.InsertMembership, workspace: _wa, rollback: true, values: WorkspaceFixtures.Membership(_wa, _b)));
        Assert.Equal(1L, await RoleSql.ExecAsync(Runtime, WorkspaceFixtures.InsertRegistry, workspace: other, rollback: true, values: [other, $"slug-{other:N}"]));
    }

    [Fact]
    public async Task S10_11_the_runtime_role_cannot_insert_registry_columns_outside_its_creation_grant()
    {
        var id = Guid.CreateVersion7();
        await RoleSql.AssertDeniedAsync(Runtime, """
            INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code, country_verified_at)
            VALUES ($1, 'x', $2, 'en', 'Etc/UTC', 'TR', 'TRY', 'unassigned', now())
            """, workspace: id, values: [id, $"slug-{id:N}"]);
        await RoleSql.AssertDeniedAsync(Runtime, """
            INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code, version)
            VALUES ($1, 'x', $2, 'en', 'Etc/UTC', 'TR', 'TRY', 'unassigned', 7)
            """, workspace: id, values: [id, $"slug-{id:N}"]);
        await RoleSql.AssertDeniedAsync(Runtime, """
            INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code, created_at)
            VALUES ($1, 'x', $2, 'en', 'Etc/UTC', 'TR', 'TRY', 'unassigned', now())
            """, workspace: id, values: [id, $"slug-{id:N}"]);
        await RoleSql.AssertDeniedAsync(Runtime, "UPDATE workspace.workspaces SET country_verified_at = now()", workspace: _wa);
        await RoleSql.AssertDeniedAsync(Runtime, "UPDATE workspace.settings SET retention_days = 30", workspace: _wa);
        await RoleSql.AssertDeniedAsync(Runtime, "DELETE FROM workspace.memberships", workspace: _wa);
    }

    [Fact]
    public async Task S10_12_runtime_without_a_scope_sees_no_rows()
    {
        foreach (var table in new[] { "workspace.workspaces", "workspace.memberships", "workspace.settings" })
        {
            Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, $"SELECT count(*) FROM {table}"));
        }
    }

    [Fact]
    public async Task S10_13_runtime_with_a_forged_user_and_no_scope_sees_no_rows()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM workspace.workspaces", user: _a));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM workspace.memberships", user: _a));
    }

    [Fact]
    public async Task S10_14_a_pooled_connection_switching_A_then_B_then_none_leaks_no_registry_or_membership_rows()
    {
        var single = new NpgsqlConnectionStringBuilder(Runtime) { MaxPoolSize = 1, MinPoolSize = 0, Pooling = true, ApplicationName = $"w01-s10-14-{Guid.NewGuid():N}" }.ConnectionString;
        int? backend = null;
        foreach (var (scope, expected) in new (Guid?, Guid[])[] { (_wa, [_wa]), (_wb, [_wb]), (null, []) })
        {
            await using var connection = new NpgsqlConnection(single);
            await connection.OpenAsync(Ct);
            backend ??= connection.ProcessID;
            Assert.Equal(backend, connection.ProcessID); // the same physical connection every time
            Assert.Equal(expected, await RoleSql.IdsOnAsync(connection, "SELECT id FROM workspace.workspaces", scope));
            Assert.Equal(expected, await RoleSql.IdsOnAsync(connection, "SELECT workspace_id FROM workspace.memberships", scope));
        }

        NpgsqlConnection.ClearPool(new NpgsqlConnection(single));
    }

    // ---------- §10.15–§10.19: creation_requests ----------

    [Fact]
    public async Task S10_15_A_cannot_see_update_or_insert_reservations_of_B_or_insert_a_completed_one()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.creation_requests", user: _a));
        Assert.Equal(0L, await RoleSql.ExecAsync(Control, "UPDATE workspace.creation_requests SET status = 'completed', status_code = 201, completed_at = now() WHERE user_id = $1",
            user: _a, values: [_b]));
        await RoleSql.AssertDeniedAsync(Control, WorkspaceFixtures.InsertReservation, user: _a, values: WorkspaceFixtures.Reservation(_b, "a-forged-key-0123456789", Guid.CreateVersion7(), "pending"));
        await RoleSql.AssertDeniedAsync(Control, WorkspaceFixtures.InsertReservation, user: _a, values: WorkspaceFixtures.Reservation(_a, "a-done-key-0123456789", Guid.CreateVersion7(), "completed"));
        // B's pending reservation is untouched: a forged completion would have changed the status and set completed_at.
        Assert.Equal("pending|", await Admin.ScalarAsync<string>(db,
            "SELECT status || '|' || coalesce(completed_at::text, '') FROM workspace.creation_requests WHERE user_id = $1", _b));
    }

    [Fact]
    public async Task S10_16_a_forged_workspace_setting_changes_nothing_for_reservations()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Control, "SELECT count(*) FROM workspace.creation_requests", user: _a, workspace: _wb));
        Assert.Equal(0L, await RoleSql.ExecAsync(Control, "UPDATE workspace.creation_requests SET lease_until = now() WHERE user_id = $1",
            user: _a, workspace: _wb, values: [_b]));
        await RoleSql.AssertDeniedAsync(Control, WorkspaceFixtures.InsertReservation, user: _a, workspace: _wb, values: WorkspaceFixtures.Reservation(_b, "a-forged-key-0123456789", Guid.CreateVersion7(), "pending"));
        await RoleSql.AssertDeniedAsync(Control, WorkspaceFixtures.InsertReservation, user: _a, workspace: _wb, values: WorkspaceFixtures.Reservation(_a, "a-done-key-0123456789", Guid.CreateVersion7(), "completed"));
    }

    [Theory]
    [InlineData("UPDATE workspace.creation_requests SET user_id = user_id")]
    [InlineData("UPDATE workspace.creation_requests SET idempotency_key = idempotency_key")]
    [InlineData("UPDATE workspace.creation_requests SET request_hash = request_hash")]
    [InlineData("UPDATE workspace.creation_requests SET created_workspace_id = created_workspace_id")]
    [InlineData("UPDATE workspace.creation_requests SET expires_at = now()")]
    [InlineData("UPDATE workspace.creation_requests SET created_at = now()")]
    [InlineData("DELETE FROM workspace.creation_requests")]
    [InlineData("TRUNCATE workspace.creation_requests")]
    public async Task S10_17_immutable_reservation_fields_cannot_be_updated_and_reservations_cannot_be_deleted(string sql)
    {
        await RoleSql.AssertDeniedAsync(Control, sql, user: _b);
    }

    [Theory]
    [InlineData("SELECT count(*) FROM workspace.creation_requests")]
    [InlineData("UPDATE workspace.creation_requests SET status = 'failed'")]
    [InlineData("DELETE FROM workspace.creation_requests")]
    public async Task S10_18_the_runtime_and_mailer_roles_have_no_reservation_access(string sql)
    {
        await RoleSql.AssertDeniedAsync(Runtime, sql, user: _b, workspace: _wb);
        await RoleSql.AssertDeniedAsync(Mailer, sql, user: _b, workspace: _wb);
        await RoleSql.AssertDeniedAsync(Runtime, WorkspaceFixtures.InsertReservation, user: _a, workspace: _wa, values: WorkspaceFixtures.Reservation(_a, "r-key-0123456789abcdef", Guid.CreateVersion7(), "pending"));
        await RoleSql.AssertDeniedAsync(Mailer, WorkspaceFixtures.InsertReservation, user: _a, values: WorkspaceFixtures.Reservation(_a, "m-key-0123456789abcdef", Guid.CreateVersion7(), "pending"));
    }

    [Fact]
    public async Task S10_19_reservation_uniqueness_one_row_per_user_and_key_independent_users_and_one_owner_per_reserved_id()
    {
        const string sameOperation = "same-operation-0123456789";

        // Two concurrent transactions of A insert the same key: the second waits on the unique index, then fails.
        await using var first = new NpgsqlConnection(Control);
        await using var second = new NpgsqlConnection(Control);
        await first.OpenAsync(Ct);
        await second.OpenAsync(Ct);
        await using var t1 = await first.BeginTransactionAsync(Ct);
        await using var t2 = await second.BeginTransactionAsync(Ct);
        await RoleSql.SetOnAsync(first, t1, _a, null);
        await RoleSql.SetOnAsync(second, t2, _a, null);
        await RoleSql.RunOnAsync(first, t1, WorkspaceFixtures.InsertReservation, WorkspaceFixtures.Reservation(_a, sameOperation, Guid.CreateVersion7(), "pending"));
        var racing = RoleSql.RunOnAsync(second, t2, WorkspaceFixtures.InsertReservation, WorkspaceFixtures.Reservation(_a, sameOperation, Guid.CreateVersion7(), "pending"));
        await WorkspaceFixtures.WaitUntilBlockedAsync(db, second.ProcessID);
        await t1.CommitAsync(Ct);
        var raced = await Assert.ThrowsAsync<PostgresException>(() => racing);
        Assert.Equal(UniqueViolation, raced.SqlState);
        Assert.Equal(1L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM workspace.creation_requests WHERE user_id = $1 AND idempotency_key = $2", _a, sameOperation));

        // The same key for B is an independent reservation.
        Assert.Equal(1L, await RoleSql.ExecAsync(Control, WorkspaceFixtures.InsertReservation, user: _b, values: WorkspaceFixtures.Reservation(_b, sameOperation, Guid.CreateVersion7(), "pending")));
        Assert.Equal(2L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM workspace.creation_requests WHERE idempotency_key = $1", sameOperation));

        // A reserved workspace id is owned by one reservation only, even across users.
        var reserved = await Admin.ScalarAsync<Guid>(db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1 AND idempotency_key = $2", _a, sameOperation);
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            RoleSql.ExecAsync(Control, WorkspaceFixtures.InsertReservation, user: _b, values: WorkspaceFixtures.Reservation(_b, "other-key-0123456789abc", reserved, "pending")));
        Assert.Equal(UniqueViolation, duplicate.SqlState);
    }
}
