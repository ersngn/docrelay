using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Npgsql;
using static DocRelay.IntegrationTests.Templates.TemplateFixtures;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 database guarantees on PostgreSQL 17.8 with the real runtime login (no superuser, no <c>SET ROLE</c>); the workspace
/// setting is set directly with <c>set_config</c>, as an attacker holding the credential could (design §6.1–§6.4, matrix
/// ISO-2, GRT-1, GRT-2, KEY-FK, RR-4). Fixture rows are written through the administrator connection.
/// </summary>
public sealed class TemplateDatabaseSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";
    private const string ForeignKeyViolation = "23503";

    private IsolatedDatabase db = null!;
    private Guid _wa;
    private Guid _wb;
    private Guid _templateA;
    private Guid _draftA;
    private Guid _publishedTemplateA;
    private Guid _publishedA;
    private Guid _templateB;
    private Guid _draftB;

    private string Runtime => db.RuntimeConnectionString;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TemplateDatabaseSecurityTests));
        _wa = await WorkspaceFixtures.SeedWorkspaceAsync(db, await WorkspaceFixtures.SeedUserAsync(db, "a"));
        _wb = await WorkspaceFixtures.SeedWorkspaceAsync(db, await WorkspaceFixtures.SeedUserAsync(db, "b"));
        _templateA = await SeedTemplateAsync(db, _wa);
        _draftA = await SeedVersionAsync(db, _wa, _templateA, 1, published: false);
        await SeedFieldAsync(db, _wa, _draftA, "a_field", 0);
        _publishedTemplateA = await SeedTemplateAsync(db, _wa);
        _publishedA = await SeedVersionAsync(db, _wa, _publishedTemplateA, 1, published: true);
        await SeedFieldAsync(db, _wa, _publishedA, "p_field", 0);
        _templateB = await SeedTemplateAsync(db, _wb);
        _draftB = await SeedVersionAsync(db, _wb, _templateB, 1, published: false);
        await SeedFieldAsync(db, _wb, _draftB, "b_field", 0);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    // ---------- ISO-2: fail closed without a scope; ISO at database level ----------

    [Theory]
    [InlineData("templates.templates")]
    [InlineData("templates.template_versions")]
    [InlineData("templates.template_fields")]
    public async Task ISO_2_without_a_workspace_setting_the_runtime_role_sees_no_row(string table)
    {
        Assert.Equal(0, await RoleSql.ScalarAsync(Runtime, $"SELECT count(*) FROM {table}"));
        Assert.True(await Admin.ScalarAsync<long>(db, $"SELECT count(*) FROM {table}") > 0); // rows exist
    }

    [Fact]
    public async Task ISO_2_without_a_workspace_setting_inserts_are_refused()
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.ExecAsync(Runtime, """
            INSERT INTO templates.templates (id, workspace_id, name, status, version, created_at, updated_at)
            VALUES (gen_random_uuid(), $1, 'x', 'draft', 1, now(), now())
            """, workspace: null, rollback: true, values: [_wa]));
        Assert.Equal(PermissionDenied, error.SqlState);
    }

    [Fact]
    public async Task ISO_rows_of_another_workspace_are_invisible_and_cannot_be_written()
    {
        Assert.Equal(2, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM templates.templates", workspace: _wa));
        Assert.Equal(0, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM templates.templates WHERE id = $1", workspace: _wa, values: [_templateB]));
        Assert.Equal(0, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM templates.template_fields WHERE template_version_id = $1", workspace: _wa, values: [_draftB]));
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, "UPDATE templates.templates SET name = 'changed' WHERE id = $1", workspace: _wa, rollback: true, values: [_templateB]));
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, "DELETE FROM templates.template_fields WHERE template_version_id = $1", workspace: _wa, rollback: true, values: [_draftB]));
        var insert = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.ExecAsync(Runtime, """
            INSERT INTO templates.templates (id, workspace_id, name, status, version, created_at, updated_at)
            VALUES (gen_random_uuid(), $1, 'x', 'draft', 1, now(), now())
            """, workspace: _wa, rollback: true, values: [_wb]));
        Assert.Equal(PermissionDenied, insert.SqlState); // WITH CHECK of tenant_scope
    }

    // ---------- GRT-1: least privilege, effective privileges ----------

    [Theory]
    [InlineData("templates.templates", "true|true|false|false|false|false")]
    [InlineData("templates.template_versions", "true|true|false|false|false|false")]
    [InlineData("templates.template_fields", "true|true|false|true|false|false")]
    public async Task GRT_1_runtime_table_privileges_are_exactly_the_designed_ones(string table, string expected)
    {
        Assert.Equal(expected, await Admin.ScalarAsync<string>(db, """
            SELECT string_agg(has_table_privilege('docrelay_app', $1, p)::text, '|' ORDER BY o)
            FROM unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES']) WITH ORDINALITY AS t(p, o)
            """, table));
        foreach (var role in new[] { "docrelay_control", "docrelay_mailer", "docrelay_scheduler" })
        {
            Assert.Equal("false", await Admin.ScalarAsync<string>(db, """
                SELECT bool_or(has_table_privilege($1, $2, p))::text
                FROM unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES']) AS t(p)
                """, role, table));
        }
    }

    [Theory]
    [InlineData("templates.templates", "name,updated_at,version")]
    [InlineData("templates.template_versions", "description,version")]
    [InlineData("templates.template_fields", "")]
    public async Task GRT_1_runtime_update_is_column_exact(string table, string columns)
    {
        var updatable = await Admin.ColumnAsync<string>(db, """
            SELECT attname::text FROM pg_attribute WHERE attrelid = $1::regclass AND attnum > 0 AND NOT attisdropped
              AND has_column_privilege('docrelay_app', $1, attname, 'UPDATE') ORDER BY attname
            """, table);
        Assert.Equal(columns, string.Join(',', updatable));
    }

    [Theory]
    [InlineData("UPDATE templates.templates SET status = 'published' WHERE id = $1")]
    [InlineData("UPDATE templates.templates SET current_published_version_id = NULL WHERE id = $1")]
    [InlineData("UPDATE templates.templates SET workspace_id = workspace_id WHERE id = $1")]
    [InlineData("DELETE FROM templates.templates WHERE id = $1")]
    [InlineData("UPDATE templates.template_versions SET status = 'published' WHERE template_id = $1")]
    [InlineData("UPDATE templates.template_versions SET revision = revision WHERE template_id = $1")]
    [InlineData("DELETE FROM templates.template_versions WHERE template_id = $1")]
    [InlineData("UPDATE templates.template_fields SET label = 'x' WHERE workspace_id = workspace_id AND $1 IS NOT NULL")]
    [InlineData("TRUNCATE templates.template_fields")]
    public async Task GRT_1_statements_outside_the_grants_are_denied(string sql)
    {
        var values = sql.Contains("$1", StringComparison.Ordinal) ? new object[] { _templateA } : [];
        await RoleSql.AssertDeniedAsync(Runtime, sql, workspace: _wa, values: values);
    }

    // ---------- GRT-2: published state is unreachable through T02's grants (restrictive policies, §6.4) ----------

    [Fact]
    public async Task GRT_2_a_published_or_pointing_template_cannot_be_inserted()
    {
        await AssertPolicyRefusesAsync("""
            INSERT INTO templates.templates (id, workspace_id, name, status, version, created_at, updated_at)
            VALUES (gen_random_uuid(), $1, 'x', 'published', 1, now(), now())
            """, _wa);
        await AssertPolicyRefusesAsync("""
            INSERT INTO templates.templates (id, workspace_id, name, status, current_published_version_id, version, created_at, updated_at)
            VALUES (gen_random_uuid(), $1, 'x', 'draft', gen_random_uuid(), 1, now(), now())
            """, _wa);
    }

    [Fact]
    public async Task GRT_2_a_published_version_cannot_be_inserted()
    {
        await AssertPolicyRefusesAsync("""
            INSERT INTO templates.template_versions (id, workspace_id, template_id, revision, status, published_at, configuration_version, version, created_at)
            VALUES (gen_random_uuid(), $1, $2, 9, 'published', now(), 1, 1, now())
            """, _wa, _templateA);
    }

    [Fact]
    public async Task GRT_2_a_published_version_cannot_be_changed()
    {
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, "UPDATE templates.template_versions SET version = version + 1 WHERE id = $1",
            workspace: _wa, rollback: true, values: [_publishedA]));
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, "UPDATE templates.template_versions SET description = 'x' WHERE id = $1",
            workspace: _wa, rollback: true, values: [_publishedA]));
        // Control: the open draft is updatable through the same grant.
        Assert.Equal(1, await RoleSql.ExecAsync(Runtime, "UPDATE templates.template_versions SET version = version + 1 WHERE id = $1",
            workspace: _wa, rollback: true, values: [_draftA]));
    }

    [Fact]
    public async Task GRT_2_fields_of_a_published_version_cannot_be_added_or_removed()
    {
        await AssertPolicyRefusesAsync($"""
            INSERT INTO templates.template_fields (id, workspace_id, template_version_id, field_key, label, type, is_required, position, config, created_at)
            VALUES (gen_random_uuid(), $1, $2, 'new_key', 'L', 'short_text', true, 5, '{ShortTextConfig}'::jsonb, now())
            """, _wa, _publishedA);
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, "DELETE FROM templates.template_fields WHERE template_version_id = $1",
            workspace: _wa, rollback: true, values: [_publishedA]));
        // Control: the draft's fields can be replaced through the same grants.
        Assert.Equal(1, await RoleSql.ExecAsync(Runtime, "DELETE FROM templates.template_fields WHERE template_version_id = $1",
            workspace: _wa, rollback: true, values: [_draftA]));
    }

    [Fact]
    public async Task RR_4_locking_reads_never_see_a_published_version_plain_reads_do()
    {
        Assert.Equal(1, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM templates.template_versions WHERE id = $1",
            workspace: _wa, values: [_publishedA]));
        Assert.Equal(0, await CountLockedAsync("FOR UPDATE", _publishedA));
        Assert.Equal(0, await CountLockedAsync("FOR SHARE", _publishedA));
        Assert.Equal(1, await CountLockedAsync("FOR UPDATE", _draftA));
    }

    // ---------- KEY-FK: composite, registry and three-column pointer keys ----------

    [Fact]
    public async Task KEY_FK_a_version_cannot_reference_a_template_of_another_workspace()
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => Admin.ExecAsync(db, """
            INSERT INTO templates.template_versions (id, workspace_id, template_id, revision, status, configuration_version, version, created_at)
            VALUES (gen_random_uuid(), $1, $2, 1, 'draft', 1, 1, now())
            """, _wa, _templateB));
        Assert.Equal(ForeignKeyViolation, error.SqlState);
        Assert.Equal("fk_templates_template_versions_template_id", error.ConstraintName);
    }

    [Fact]
    public async Task KEY_FK_a_field_cannot_reference_a_version_of_another_workspace()
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => SeedFieldAsync(db, _wa, _draftB, "x", 3));
        Assert.Equal(ForeignKeyViolation, error.SqlState);
        Assert.Equal("fk_templates_template_fields_template_version_id", error.ConstraintName);
    }

    [Fact]
    public async Task KEY_FK_the_published_pointer_must_name_a_version_of_the_same_template()
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => Admin.ExecAsync(db,
            "UPDATE templates.templates SET current_published_version_id = $2 WHERE id = $1", _templateA, _publishedA));
        Assert.Equal(ForeignKeyViolation, error.SqlState);
        Assert.Equal("fk_templates_templates_current_published_version_id", error.ConstraintName);
    }

    [Fact]
    public async Task KEY_FK_every_table_references_the_workspace_registry()
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => SeedTemplateAsync(db, Guid.CreateVersion7()));
        Assert.Equal(ForeignKeyViolation, error.SqlState);
        Assert.Equal("fk_templates_templates_workspace", error.ConstraintName);
    }

    // ---------- negative controls: the catalog checks detect each weakening ----------

    [Theory]
    [InlineData("DROP POLICY version_update_draft_only ON templates.template_versions")]
    [InlineData("DROP POLICY version_update_draft_only ON templates.template_versions; CREATE POLICY version_update_draft_only ON templates.template_versions FOR UPDATE USING (status = 'draft') WITH CHECK (status = 'draft')")]
    [InlineData("DROP POLICY fields_of_draft_only_delete ON templates.template_fields")]
    [InlineData("GRANT UPDATE (status) ON templates.template_versions TO docrelay_app")]
    [InlineData("GRANT TRUNCATE ON templates.template_fields TO docrelay_app")]
    [InlineData("GRANT DELETE ON templates.templates TO docrelay_app")]
    [InlineData("ALTER TABLE templates.templates DROP CONSTRAINT fk_templates_templates_current_published_version_id")]
    [InlineData("ALTER TABLE templates.template_fields ALTER COLUMN config SET DEFAULT '{}'::jsonb")]
    [InlineData("CREATE POLICY open_all ON templates.templates USING (true)")]
    public async Task Negative_control_the_catalog_invariants_detect_each_weakening(string mutation)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(TenantTestHelpers.Ct);
        await using var transaction = await connection.BeginTransactionAsync(TenantTestHelpers.Ct);
#pragma warning disable CA2100 // test-only constant DDL
        await using (var command = new NpgsqlCommand(mutation, connection, transaction))
#pragma warning restore CA2100
        {
            await command.ExecuteNonQueryAsync(TenantTestHelpers.Ct);
        }

        var violations = await CatalogInvariants.FindViolationsAsync(connection, transaction);
        await transaction.RollbackAsync(TenantTestHelpers.Ct);
        Assert.Contains(violations, v => v.StartsWith("templates", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("version_update_draft_only", "templates.template_versions")]
    [InlineData("fields_of_draft_only_delete", "templates.template_fields")]
    public async Task Negative_control_without_the_restrictive_policy_the_published_rows_become_writable(string policy, string table)
    {
        await using var mutated = await IsolatedDatabase.CreateAsync(fixture, $"{nameof(TemplateDatabaseSecurityTests)}_nc");
        var ws = await WorkspaceFixtures.SeedWorkspaceAsync(mutated, await WorkspaceFixtures.SeedUserAsync(mutated, "nc"));
        var template = await SeedTemplateAsync(mutated, ws);
        var published = await SeedVersionAsync(mutated, ws, template, 1, published: true);
        await SeedFieldAsync(mutated, ws, published, "k", 0);
        await Admin.ExecAsync(mutated, $"DROP POLICY {policy} ON {table}");

        var sql = table.EndsWith("versions", StringComparison.Ordinal)
            ? "UPDATE templates.template_versions SET version = version + 1 WHERE id = $1"
            : "DELETE FROM templates.template_fields WHERE template_version_id = $1";
        Assert.Equal(1, await RoleSql.ExecAsync(mutated.RuntimeConnectionString, sql, workspace: ws, rollback: true, values: [published]));
    }

    private async Task AssertPolicyRefusesAsync(string sql, params object[] values)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            RoleSql.ExecAsync(Runtime, sql, workspace: _wa, rollback: true, values: values));
        Assert.Equal(PermissionDenied, error.SqlState); // new row violates row-level security policy
    }

    private async Task<long> CountLockedAsync(string mode, Guid version)
    {
        await using var connection = new NpgsqlConnection(Runtime);
        await connection.OpenAsync(TenantTestHelpers.Ct);
        await using var transaction = await connection.BeginTransactionAsync(TenantTestHelpers.Ct);
        await RoleSql.SetOnAsync(connection, transaction, null, _wa);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand($"SELECT id FROM templates.template_versions WHERE id = $1 {mode}", connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = version });
        long rows = 0;
        await using (var reader = await command.ExecuteReaderAsync(TenantTestHelpers.Ct))
        {
            while (await reader.ReadAsync(TenantTestHelpers.Ct))
            {
                rows++;
            }
        }

        await transaction.RollbackAsync(TenantTestHelpers.Ct);
        return rows;
    }
}
