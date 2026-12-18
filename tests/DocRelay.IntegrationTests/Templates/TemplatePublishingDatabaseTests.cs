using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Npgsql;
using static DocRelay.IntegrationTests.Templates.TemplateFixtures;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T03-T01 database guarantees on PostgreSQL 17.8 with the real runtime login (design T03 §3, §5; matrix IMM-1, IMM-2a/2b,
/// IMM-4, IMM-6, PTR-1 to PTR-3, ARC-4, ARC-6). Expectations come from the approved design, not from the scripts: published
/// versions and their fields never change, the pointer only names a published version of the same template and only moves
/// forward, archive is terminal, and the guards refuse a field write that races a publish. Each layer has its own negative
/// control on a mutated database. Fixture rows are written through the administrator connection; drafts get their fields
/// before they are promoted (the field-write guard applies to the administrator too).
/// </summary>
public sealed class TemplatePublishingDatabaseTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";

    private IsolatedDatabase db = null!;
    private Guid _ws;
    private Guid _draftTemplate;
    private Guid _draft;
    private Guid _publishedTemplate;
    private Guid _published;
    private Guid _archivedTemplate;

    private string Runtime => db.RuntimeConnectionString;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TemplatePublishingDatabaseTests));
        (_ws, _draftTemplate, _draft, _publishedTemplate, _published, _archivedTemplate) = await SeedAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    // ---------- IMM-1, IMM-4: the version row ----------

    [Theory]
    [InlineData("status = 'draft', published_at = NULL, name = NULL")]
    [InlineData("published_at = now()")]
    [InlineData("name = 'changed'")]
    [InlineData("description = 'changed'")]
    [InlineData("version = version + 1")]
    public async Task IMM_1_a_published_version_row_does_not_change(string assignment)
    {
        var before = await RowAsync("template_versions", _published);
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, $"UPDATE templates.template_versions SET {assignment} WHERE id = $1",
            workspace: _ws, rollback: false, values: [_published]));
        Assert.Equal(before, await RowAsync("template_versions", _published));
    }

    [Fact]
    public async Task IMM_4_a_promotion_is_complete_or_refused_and_a_version_never_becomes_archived()
    {
        await AssertRefusedAsync(PermissionDenied, "version_update_from_draft",
            "UPDATE templates.template_versions SET status = 'published', published_at = now() WHERE id = $1", _draft);
        await AssertRefusedAsync(PermissionDenied, "version_update_from_draft",
            "UPDATE templates.template_versions SET status = 'published', name = 'N' WHERE id = $1", _draft);
        await AssertRefusedAsync(PermissionDenied, "version_update_from_draft",
            "UPDATE templates.template_versions SET status = 'archived' WHERE id = $1", _draft);
        Assert.Equal(1, await RoleSql.ExecAsync(Runtime,
            "UPDATE templates.template_versions SET status = 'published', published_at = now(), name = 'N', version = version + 1 WHERE id = $1",
            workspace: _ws, rollback: true, values: [_draft]));
    }

    // ---------- IMM-2a / IMM-2b: each layer alone refuses field writes of a published version ----------

    [Fact]
    public async Task IMM_2a_with_only_the_guard_dropped_the_insert_policy_still_refuses()
    {
        await using var mutated = await IsolatedDatabase.CreateAsync(fixture, $"{nameof(TemplatePublishingDatabaseTests)}_2a");
        var (ws, _, _, _, published, _) = await SeedAsync(mutated);
        await Admin.ExecAsync(mutated, "DROP TRIGGER guard_field_write ON templates.template_fields");
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            RoleSql.ExecAsync(mutated.RuntimeConnectionString, InsertField, workspace: ws, rollback: true, values: [ws, published]));
        Assert.Equal(PermissionDenied, error.SqlState);
        Assert.Equal(0, await RoleSql.ExecAsync(mutated.RuntimeConnectionString, "DELETE FROM templates.template_fields WHERE template_version_id = $1",
            workspace: ws, rollback: true, values: [published]));

        // Both layers removed: the published version's fields become writable (proves this test reaches them).
        await Admin.ExecAsync(mutated, "DROP POLICY fields_of_draft_only_insert ON templates.template_fields");
        Assert.Equal(1, await RoleSql.ExecAsync(mutated.RuntimeConnectionString, InsertField, workspace: ws, rollback: true, values: [ws, published]));
    }

    [Fact]
    public async Task IMM_2b_with_only_the_policies_dropped_the_guard_still_refuses()
    {
        await using var mutated = await IsolatedDatabase.CreateAsync(fixture, $"{nameof(TemplatePublishingDatabaseTests)}_2b");
        var (ws, _, _, _, published, _) = await SeedAsync(mutated);
        await Admin.ExecAsync(mutated, "DROP POLICY fields_of_draft_only_insert ON templates.template_fields; DROP POLICY fields_of_draft_only_delete ON templates.template_fields");
        foreach (var sql in new[] { InsertField, "DELETE FROM templates.template_fields WHERE template_version_id = $2 AND $1 IS NOT NULL" })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                RoleSql.ExecAsync(mutated.RuntimeConnectionString, sql, workspace: ws, rollback: true, values: [ws, published]));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Contains("non-draft version", error.MessageText, StringComparison.Ordinal);
        }
    }

    // ---------- IMM-6: a field write racing an uncommitted publish ----------

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task IMM_6_a_field_write_racing_an_uncommitted_publish_waits_and_is_refused(bool publisherHoldsTheDraftLock, bool deleteOnly)
    {
        var (refused, waited) = await RaceAsync(db, _ws, _draft, publisherHoldsTheDraftLock, deleteOnly);
        Assert.True(waited, "the racing write did not wait for the publisher");
        Assert.NotNull(refused);
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused!.SqlState);
        Assert.Equal(["required_0"], await Admin.ColumnAsync<string>(db,
            "SELECT field_key FROM templates.template_fields WHERE template_version_id = $1 ORDER BY position", _draft));
    }

    [Fact]
    public async Task IMM_6_negative_control_without_the_guard_the_racing_insert_lands_in_the_published_version()
    {
        await using var mutated = await IsolatedDatabase.CreateAsync(fixture, $"{nameof(TemplatePublishingDatabaseTests)}_6nc");
        var (ws, _, draft, _, _, _) = await SeedAsync(mutated);
        await Admin.ExecAsync(mutated, "DROP TRIGGER guard_field_write ON templates.template_fields");
        Assert.Null((await RaceAsync(mutated, ws, draft, publisherHoldsTheDraftLock: true, deleteOnly: false)).Error);
        Assert.Equal(("published", 2L), (await Admin.ScalarAsync<string>(mutated, "SELECT status FROM templates.template_versions WHERE id = $1", draft),
            await Admin.ScalarAsync<long>(mutated, "SELECT count(*) FROM templates.template_fields WHERE template_version_id = $1", draft)));
    }

    // ---------- PTR-1 to PTR-3: the published pointer ----------

    [Fact]
    public async Task PTR_1_the_pointer_names_only_a_published_version_of_the_same_template()
    {
        // Another template's published version, then the template's own draft.
        await AssertRefusedAsync(PermissionDenied, "template_pointer_published",
            "UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", _draftTemplate, _published);
        await AssertRefusedAsync(PermissionDenied, "template_pointer_published",
            "UPDATE templates.templates SET status = 'published', current_published_version_id = $2 WHERE id = $1", _draftTemplate, _draft);
    }

    [Theory]
    [InlineData("SET current_published_version_id = NULL", "changes only by a publish")]
    [InlineData("SET status = 'draft', current_published_version_id = NULL", "status transition refused")]
    public async Task PTR_2_a_published_template_never_loses_its_pointer_or_returns_to_draft(string assignment, string reason)
    {
        await AssertRefusedAsync(PostgresErrorCodes.CheckViolation, reason, $"UPDATE templates.templates {assignment} WHERE id = $1", _publishedTemplate);
    }

    [Fact]
    public async Task PTR_2_the_pointer_only_moves_forward_and_a_missing_revision_fails_closed()
    {
        var second = await SeedVersionAsync(db, _ws, _publishedTemplate, 2, published: false);
        await SeedFieldAsync(db, _ws, second, "required_0", 0);

        // Republish: promote revision 2 and move the pointer forward in one transaction (as the runtime role) — accepted.
        await using (var connection = new NpgsqlConnection(Runtime))
        {
            await connection.OpenAsync(TenantTestHelpers.Ct);
            await using var transaction = await connection.BeginTransactionAsync(TenantTestHelpers.Ct);
            await RoleSql.SetOnAsync(connection, transaction, null, _ws);
            Assert.Equal(1, await RoleSql.RunOnAsync(connection, transaction,
                "UPDATE templates.template_versions SET status = 'published', published_at = now(), name = 'N2', version = version + 1 WHERE id = $1", [second]));
            Assert.Equal(1, await RoleSql.RunOnAsync(connection, transaction,
                "UPDATE templates.templates SET current_published_version_id = $2, version = version + 1 WHERE id = $1", [_publishedTemplate, second]));
            await transaction.CommitAsync(TenantTestHelpers.Ct);
        }

        // Backwards, and to a revision row that does not exist (fail closed), even for the administrator.
        var backwards = await Assert.ThrowsAsync<PostgresException>(() => Admin.ExecAsync(db,
            "UPDATE templates.templates SET current_published_version_id = $2 WHERE id = $1", _publishedTemplate, _published));
        Assert.Equal((PostgresErrorCodes.CheckViolation, true), (backwards.SqlState, backwards.MessageText.Contains("only moves forward", StringComparison.Ordinal)));
        var missing = await Assert.ThrowsAsync<PostgresException>(() => Admin.ExecAsync(db,
            "ALTER TABLE templates.templates DROP CONSTRAINT fk_templates_templates_current_published_version_id; "
            + "UPDATE templates.templates SET current_published_version_id = gen_random_uuid() WHERE id = '" + _publishedTemplate + "'"));
        Assert.Equal((PostgresErrorCodes.CheckViolation, true), (missing.SqlState, missing.MessageText.Contains("only moves forward", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PTR_3_the_state_check_pairs_status_and_pointer()
    {
        var published = await Assert.ThrowsAsync<PostgresException>(() =>
            Admin.ExecAsync(db, "UPDATE templates.templates SET status = 'published' WHERE id = $1", _draftTemplate));
        Assert.Equal(("23514", "ck_templates_pointer_state"), (published.SqlState, published.ConstraintName));
        var draftWithPointer = await Assert.ThrowsAsync<PostgresException>(() => Admin.ExecAsync(db, """
            INSERT INTO templates.templates (id, workspace_id, name, status, current_published_version_id, version, created_at, updated_at)
            VALUES (gen_random_uuid(), $1, 'x', 'draft', gen_random_uuid(), 1, now(), now())
            """, _ws));
        Assert.Equal(("23514", "ck_templates_pointer_state"), (draftWithPointer.SqlState, draftWithPointer.ConstraintName));
        var versionState = await Assert.ThrowsAsync<PostgresException>(() =>
            Admin.ExecAsync(db, "UPDATE templates.template_versions SET name = 'x' WHERE id = $1", _draft));
        Assert.Equal(("23514", "ck_template_versions_state"), (versionState.SqlState, versionState.ConstraintName));
    }

    // ---------- ARC-4, ARC-6: archive ----------

    [Theory]
    [InlineData("SET status = 'published'")]
    [InlineData("SET status = 'draft'")]
    [InlineData("SET name = 'renamed', version = version + 1")]
    public async Task ARC_4_an_archived_template_never_changes_again(string assignment)
    {
        await AssertRefusedAsync(PostgresErrorCodes.CheckViolation, "archived template does not change",
            $"UPDATE templates.templates {assignment} WHERE id = $1", _archivedTemplate);
    }

    [Fact]
    public async Task ARC_6_locking_reads_of_published_and_archived_templates_still_find_them()
    {
        foreach (var template in new[] { _publishedTemplate, _archivedTemplate, _draftTemplate })
        {
            Assert.Equal(1, await RoleSql.ScalarAsync(Runtime,
                "SELECT count(*) FROM (SELECT id FROM templates.templates WHERE id = $1 FOR NO KEY UPDATE) x", workspace: _ws, values: [template]));
        }
    }

    [Fact]
    public async Task ISO_without_a_workspace_scope_nothing_is_visible_or_writable()
    {
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime,
            "UPDATE templates.template_versions SET status = 'published', published_at = now(), name = 'N', version = version + 1 WHERE id = $1",
            workspace: null, rollback: true, values: [_draft]));
        Assert.Equal(0, await RoleSql.ExecAsync(Runtime, "UPDATE templates.templates SET status = 'archived' WHERE id = $1",
            workspace: null, rollback: true, values: [_draftTemplate]));
        var insert = await Assert.ThrowsAsync<PostgresException>(() =>
            RoleSql.ExecAsync(Runtime, InsertField, workspace: null, rollback: true, values: [_ws, _draft]));
        Assert.Contains(insert.SqlState, new[] { PermissionDenied, PostgresErrorCodes.CheckViolation });
    }

    [Fact]
    public async Task ARC_6_negative_control_a_restrictive_policy_instead_of_the_trigger_hides_archived_rows_from_locking_reads()
    {
        await using var mutated = await IsolatedDatabase.CreateAsync(fixture, $"{nameof(TemplatePublishingDatabaseTests)}_arc6");
        var (ws, _, _, _, _, archived) = await SeedAsync(mutated);
        await Admin.ExecAsync(mutated, "DROP TRIGGER guard_template_transition ON templates.templates; "
            + "CREATE POLICY not_archived ON templates.templates AS RESTRICTIVE FOR UPDATE USING (status <> 'archived')");
        Assert.Equal(0, await RoleSql.ScalarAsync(mutated.RuntimeConnectionString,
            "SELECT count(*) FROM (SELECT id FROM templates.templates WHERE id = $1 FOR NO KEY UPDATE) x", workspace: ws, values: [archived]));
    }

    // ---------- behavioural negative controls on mutated databases ----------

    [Theory]
    [InlineData("DROP TRIGGER guard_template_transition ON templates.templates", "UPDATE templates.templates SET status = 'draft' WHERE id = $1", "archived")]
    [InlineData("DROP TRIGGER guard_template_transition ON templates.templates; ALTER TABLE templates.templates DROP CONSTRAINT ck_templates_pointer_state",
        "UPDATE templates.templates SET current_published_version_id = NULL WHERE id = $1", "published")]
    [InlineData("DROP POLICY template_pointer_published ON templates.templates",
        "UPDATE templates.templates SET status = 'published', current_published_version_id = (SELECT v.id FROM templates.template_versions v WHERE v.template_id = $1) WHERE id = $1", "draft")]
    [InlineData("DROP POLICY version_update_from_draft ON templates.template_versions",
        "UPDATE templates.template_versions SET name = 'changed' WHERE template_id = $1", "published")]
    public async Task Negative_control_each_backstop_removed_lets_its_statement_through(string mutation, string statement, string target)
    {
        await using var mutated = await IsolatedDatabase.CreateAsync(fixture, $"{nameof(TemplatePublishingDatabaseTests)}_nc");
        var (ws, draftTemplate, _, publishedTemplate, _, archivedTemplate) = await SeedAsync(mutated);
        await Admin.ExecAsync(mutated, mutation);
        var template = target switch { "archived" => archivedTemplate, "published" => publishedTemplate, _ => draftTemplate };
        Assert.Equal(1, await RoleSql.ExecAsync(mutated.RuntimeConnectionString, statement, workspace: ws, rollback: true, values: [template]));
    }

    // ---------- helpers ----------

    private const string InsertField = """
        INSERT INTO templates.template_fields (id, workspace_id, template_version_id, field_key, label, type, is_required, position, config, created_at)
        VALUES (gen_random_uuid(), $1, $2, 'new_key', 'L', 'short_text', true, 7, '{"schemaVersion":1}'::jsonb, now())
        """;

    /// <summary>A workspace with a draft template (one required field), a published template and an archived template.</summary>
    private static async Task<(Guid Ws, Guid DraftTemplate, Guid Draft, Guid PublishedTemplate, Guid Published, Guid ArchivedTemplate)> SeedAsync(IsolatedDatabase target)
    {
        var ws = await WorkspaceFixtures.SeedWorkspaceAsync(target, await WorkspaceFixtures.SeedUserAsync(target, "t03"));
        var draftTemplate = await SeedTemplateAsync(target, ws);
        var draft = await SeedVersionAsync(target, ws, draftTemplate, 1, published: false);
        await SeedFieldAsync(target, ws, draft, "required_0", 0);
        var publishedTemplate = await SeedTemplateAsync(target, ws);
        var published = await SeedVersionAsync(target, ws, publishedTemplate, 1, published: false);
        await SeedFieldAsync(target, ws, published, "required_0", 0);
        await PromoteAsync(target, publishedTemplate, published);
        var archivedTemplate = await SeedTemplateAsync(target, ws);
        var archivedDraft = await SeedVersionAsync(target, ws, archivedTemplate, 1, published: false);
        await SeedFieldAsync(target, ws, archivedDraft, "required_0", 0);
        await Admin.ExecAsync(target, "UPDATE templates.templates SET status = 'archived' WHERE id = $1", archivedTemplate);
        return (ws, draftTemplate, draft, publishedTemplate, published, archivedTemplate);
    }

    /// <summary>
    /// Session A (the runtime role) runs the publish statements on <paramref name="draft"/> (optionally after the RS-41 draft
    /// lock) and holds its transaction; session B (the runtime role, without the draft lock) inserts and deletes fields of the
    /// same version; B's wait on A is observed in <c>pg_stat_activity</c>, then A commits. Returns B's error, or null when B
    /// committed. Deterministic: no sleeps.
    /// </summary>
    private static async Task<(PostgresException? Error, bool Waited)> RaceAsync(IsolatedDatabase target, Guid ws, Guid draft, bool publisherHoldsTheDraftLock, bool deleteOnly)
    {
        await using var a = new NpgsqlConnection(target.RuntimeConnectionString);
        await a.OpenAsync(TenantTestHelpers.Ct);
        await using var aTx = await a.BeginTransactionAsync(TenantTestHelpers.Ct);
        await RoleSql.SetOnAsync(a, aTx, null, ws);
        if (publisherHoldsTheDraftLock)
        {
            Assert.Equal(1, await RoleSql.RunOnAsync(a, aTx, "SELECT count(*) FROM (SELECT id FROM templates.template_versions WHERE id = $1 FOR UPDATE) x", [draft]));
        }

        Assert.Equal(1, await RoleSql.RunOnAsync(a, aTx,
            "UPDATE templates.template_versions SET status = 'published', published_at = now(), name = 'N', version = version + 1 WHERE id = $1", [draft]));

        await using var b = new NpgsqlConnection(target.RuntimeConnectionString);
        await b.OpenAsync(TenantTestHelpers.Ct);
        await using var bTx = await b.BeginTransactionAsync(TenantTestHelpers.Ct);
        await RoleSql.SetOnAsync(b, bTx, null, ws);
        int bPid;
        await using (var pid = new NpgsqlCommand("SELECT pg_backend_pid()", b, bTx))
        {
            bPid = (int)(await pid.ExecuteScalarAsync(TenantTestHelpers.Ct))!;
        }

        var write = deleteOnly
            ? RoleSql.RunOnAsync(b, bTx, "DELETE FROM templates.template_fields WHERE template_version_id = $1", [draft])
            : RoleSql.RunOnAsync(b, bTx, InsertField, [ws, draft]);
        var blocked = await Task.WhenAny(write, WorkspaceFixtures.WaitUntilBlockedAsync(target, bPid));
        if (blocked != write)
        {
            await aTx.CommitAsync(TenantTestHelpers.Ct);
        }

        try
        {
            await write;
            await bTx.CommitAsync(TenantTestHelpers.Ct);
            if (blocked == write)
            {
                await aTx.CommitAsync(TenantTestHelpers.Ct);
            }

            return (null, blocked != write);
        }
        catch (PostgresException error)
        {
            return (error, blocked != write);
        }
    }

    private async Task AssertRefusedAsync(string sqlState, string reason, string sql, params object[] values)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.ExecAsync(Runtime, sql, workspace: _ws, rollback: true, values: values));
        Assert.Equal(sqlState, error.SqlState);
        Assert.Contains(reason, error.MessageText, StringComparison.Ordinal);
    }

    private Task<string> RowAsync(string table, Guid id) =>
        Admin.ScalarAsync<string>(db, $"SELECT row_to_json(r)::text FROM templates.{table} r WHERE id = $1", id);
}
