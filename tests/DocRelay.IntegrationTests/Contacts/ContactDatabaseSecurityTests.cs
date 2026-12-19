using System.Net;
using DocRelay.Contacts.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// C01 database guarantees on PostgreSQL 17.8 with the real role logins (no superuser, no <c>SET ROLE</c>); settings set directly
/// with <c>set_config</c> as an attacker with the credential could (design §5.2, §6 I-1..I-4, I-6; matrix DB-*). Fixture rows are
/// written through the administrator connection.
/// </summary>
public sealed class ContactDatabaseSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";
    private const string CheckViolation = "23514";

    private static readonly string[] UpdatableColumns =
        ["type", "display_name", "search_key", "email", "email_normalized", "locale", "external_ref", "archived_at", "version", "updated_at"];

    private IsolatedDatabase db = null!;
    private Guid _wa;
    private Guid _wb;
    private Guid _contactA;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Runtime => db.RuntimeConnectionString;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ContactDatabaseSecurityTests));
        _wa = await WorkspaceFixtures.SeedWorkspaceAsync(db, await WorkspaceFixtures.SeedUserAsync(db, "a"));
        _wb = await WorkspaceFixtures.SeedWorkspaceAsync(db, await WorkspaceFixtures.SeedUserAsync(db, "b"));
        _contactA = await SeedContactAsync(_wa, "a@example.test");
        await SeedContactAsync(_wb, "b@example.test");
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    private async Task<Guid> SeedContactAsync(Guid workspace, string email, bool archived = false)
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO contacts.contacts (id, workspace_id, type, display_name, search_key, email, email_normalized, locale, archived_at, version, created_at, updated_at)
            VALUES ($1, $2, 'person', 'Synthetic', 'synthetic', $3, lower($3 COLLATE "C"), 'en', CASE WHEN $4 THEN now() END, 1, now(), now())
            """, id, workspace, email, archived);
        return id;
    }

    // ---------- DB-CAT-01: the exact catalog (I-1..I-4) ----------

    [Fact]
    public async Task DB_CAT_01_rls_policy_grants_indexes_checks_and_foreign_key_are_exactly_as_designed()
    {
        Assert.Equal("true|true", await Admin.ScalarAsync<string>(db,
            "SELECT relrowsecurity::text || '|' || relforcerowsecurity::text FROM pg_class WHERE oid = 'contacts.contacts'::regclass"));
        Assert.Equal(["tenant_scope|ALL|{public}|(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)|(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)"],
            await Admin.ColumnAsync<string>(db, """
                SELECT policyname || '|' || cmd || '|' || roles::text || '|' || qual || '|' || with_check FROM pg_policies
                WHERE schemaname = 'contacts' AND tablename = 'contacts'
                """));

        // Effective privileges (inherited ones included), not GRANT text.
        Assert.Equal("true|true|false|false|false|false", await Admin.ScalarAsync<string>(db, """
            SELECT string_agg(has_table_privilege('docrelay_app', 'contacts.contacts', p)::text, '|' ORDER BY o)
            FROM unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES']) WITH ORDINALITY AS t(p, o)
            """));
        var updatable = await Admin.ColumnAsync<string>(db, """
            SELECT attname FROM pg_attribute WHERE attrelid = 'contacts.contacts'::regclass AND attnum > 0 AND NOT attisdropped
              AND has_column_privilege('docrelay_app', 'contacts.contacts', attname, 'UPDATE') ORDER BY attname
            """);
        Assert.Equal(UpdatableColumns.Order(StringComparer.Ordinal), updatable);
        foreach (var role in new[] { "docrelay_control", "docrelay_mailer", "docrelay_scheduler" })
        {
            Assert.False(await Admin.ScalarAsync<bool>(db,
                "SELECT has_any_column_privilege($1, 'contacts.contacts', 'SELECT') OR has_any_column_privilege($1, 'contacts.contacts', 'INSERT') OR has_any_column_privilege($1, 'contacts.contacts', 'UPDATE')", role));
        }

        Assert.Equal(
        [
            "CREATE INDEX ix_contacts_contacts_1 ON contacts.contacts USING btree (workspace_id, email_normalized)",
            "CREATE INDEX ix_contacts_contacts_2 ON contacts.contacts USING btree (workspace_id, updated_at DESC, id DESC)",
            "CREATE UNIQUE INDEX pk_contacts ON contacts.contacts USING btree (id)",
            "CREATE UNIQUE INDEX uq_contacts_contacts_active_email ON contacts.contacts USING btree (workspace_id, email_normalized) WHERE (archived_at IS NULL)",
            "CREATE UNIQUE INDEX uq_contacts_contacts_workspace_id ON contacts.contacts USING btree (workspace_id, id)",
        ], await Admin.ColumnAsync<string>(db, "SELECT pg_get_indexdef(indexrelid) FROM pg_index WHERE indrelid = 'contacts.contacts'::regclass ORDER BY 1"));

        Assert.Equal(
        [
            "ck_contacts_email_ascii", "ck_contacts_email_normalized", "ck_contacts_id_not_empty", "ck_contacts_id_uuidv7", "ck_contacts_locale",
            "ck_contacts_type", "ck_contacts_version",
        ], await Admin.ColumnAsync<string>(db, "SELECT conname FROM pg_constraint WHERE conrelid = 'contacts.contacts'::regclass AND contype = 'c' ORDER BY 1"));
        Assert.Equal("fk_contacts_contacts_workspace|r|workspace.workspaces", await Admin.ScalarAsync<string>(db, """
            SELECT conname || '|' || confdeltype::text || '|' || confrelid::regclass::text FROM pg_constraint
            WHERE conrelid = 'contacts.contacts'::regclass AND contype = 'f'
            """));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM pg_trigger WHERE tgrelid = 'contacts.contacts'::regclass AND NOT tgisinternal"));
    }

    /// <summary>
    /// DB-CAT-02 (architect m-5): the tripwire for the accepted workspace-status limitation (RS-37 reads the registry status
    /// without a lock), and RS-37's grant. W02 (ADR-023) grants docrelay_app UPDATE on exactly five registry columns, never
    /// <c>status</c>, so no runtime role can still change a workspace's status under a running mutation.
    /// </summary>
    [Fact]
    public async Task DB_CAT_02_no_runtime_role_can_update_the_registry_status_and_the_app_keeps_its_membership_column_update()
    {
        foreach (var role in new[] { "docrelay_app", "docrelay_control", "docrelay_mailer", "docrelay_scheduler" })
        {
            Assert.False(await Admin.ScalarAsync<bool>(db, "SELECT has_column_privilege($1, 'workspace.workspaces', 'status', 'UPDATE')", role), role);
        }

        foreach (var role in new[] { "docrelay_control", "docrelay_mailer", "docrelay_scheduler" })
        {
            Assert.False(await Admin.ScalarAsync<bool>(db, "SELECT has_any_column_privilege($1, 'workspace.workspaces', 'UPDATE')", role), role);
        }

        Assert.Equal(["locale", "name", "time_zone", "updated_at", "version"], await Admin.ColumnAsync<string>(db, """
            SELECT a.attname::text FROM pg_attribute a
            WHERE a.attrelid = 'workspace.workspaces'::regclass AND a.attnum > 0 AND NOT a.attisdropped
              AND has_column_privilege('docrelay_app', 'workspace.workspaces', a.attname, 'UPDATE')
            ORDER BY 1
            """));

        Assert.True(await Admin.ScalarAsync<bool>(db, "SELECT has_column_privilege('docrelay_app', 'workspace.memberships', 'status', 'UPDATE')"));
    }

    // ---------- DB-RLS-01, DB-IMM-01 (I-1..I-3) ----------

    [Fact]
    public async Task DB_RLS_01_no_scope_sees_nothing_another_scope_sees_only_its_rows_and_a_forged_insert_is_refused()
    {
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM contacts.contacts"));
        Assert.Equal(0L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM contacts.contacts WHERE workspace_id = $1", workspace: _wb, values: [_wa]));
        Assert.Equal(1L, await RoleSql.ScalarAsync(Runtime, "SELECT count(*) FROM contacts.contacts", workspace: _wb));
        Assert.Equal(0L, await RoleSql.ExecAsync(Runtime, "UPDATE contacts.contacts SET display_name = 'x' WHERE id = $1", workspace: _wb, values: [_contactA]));

        var denied = await RoleSql.DeniedAsync(Runtime, """
            INSERT INTO contacts.contacts (id, workspace_id, type, display_name, search_key, email, email_normalized, locale, version, created_at, updated_at)
            VALUES ($1, $2, 'person', 'x', 'x', 'x@example.test', 'x@example.test', 'en', 1, now(), now())
            """, workspace: _wb, values: [Guid.CreateVersion7(), _wa]);
        Assert.Equal(PermissionDenied, denied.SqlState); // the WITH CHECK half of tenant_scope
    }

    [Theory]
    [InlineData("UPDATE contacts.contacts SET id = gen_random_uuid()")]
    [InlineData("UPDATE contacts.contacts SET workspace_id = workspace_id")]
    [InlineData("UPDATE contacts.contacts SET created_at = now()")]
    [InlineData("DELETE FROM contacts.contacts")]
    [InlineData("TRUNCATE contacts.contacts")]
    public async Task DB_IMM_01_identity_columns_are_immutable_and_nothing_can_be_deleted(string sql)
    {
        var denied = await RoleSql.DeniedAsync(Runtime, sql, workspace: _wa);
        Assert.Equal(PermissionDenied, denied.SqlState);
    }

    // ---------- DB-CHECK-01 (I-6) ----------

    /// <summary>
    /// The CHECK expressions, copied from the migrated catalog, hold under a Turkish ICU default collation, where a plain
    /// <c>lower()</c> maps 'I' to a dotless 'ı' (the measured D01 hazard). Negative control: the same table with plain
    /// <c>lower(email)</c> accepts the dotless form, which proves the database really is Turkish.
    /// </summary>
    [Fact]
    public async Task DB_CHECK_01_email_checks_are_collation_independent_under_a_turkish_icu_default()
    {
        var checks = await Admin.ColumnAsync<string>(db, """
            SELECT pg_get_constraintdef(oid) FROM pg_constraint
            WHERE conrelid = 'contacts.contacts'::regclass AND conname IN ('ck_contacts_email_ascii', 'ck_contacts_email_normalized') ORDER BY conname
            """);
        var name = $"c01_tr_{Guid.NewGuid():N}"[..30];
        await Admin.ExecAsync(db, $"CREATE DATABASE {name} TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'tr-TR' LOCALE 'C'");
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Database = name };
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(Ct);
            await ExecAsync(connection, $"CREATE TABLE c (email text NOT NULL, email_normalized text NOT NULL, {string.Join(", ", checks)})");
            await ExecAsync(connection, "CREATE TABLE plain (email text NOT NULL, email_normalized text NOT NULL, CHECK (email_normalized = lower(email)))");
            Assert.Equal("ı@x.test", await ScalarAsync(connection, "SELECT lower('I@X.TEST')")); // the hazard is real here

            await ExecAsync(connection, "INSERT INTO c VALUES ('I@X.TEST', 'i@x.test')");
            Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, "INSERT INTO c VALUES ('I@X.TEST', 'ı@x.test')"))).SqlState);
            Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, "INSERT INTO c VALUES ('ayşe@x.test', 'ayşe@x.test')"))).SqlState);
            Assert.Equal(CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, "INSERT INTO c VALUES ('a b@x.test', 'a b@x.test')"))).SqlState);
            await ExecAsync(connection, "INSERT INTO plain VALUES ('I@X.TEST', 'ı@x.test')"); // negative control
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await Admin.ExecAsync(db, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        }
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql)
    {
#pragma warning disable CA2100 // test-only constant DDL and fixture statements
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return (string?)await command.ExecuteScalarAsync(Ct);
    }
}

/// <summary>
/// DB-GEN-01 (backend standards §7): the SQL the Contacts context actually sends while the real flows run as
/// <c>docrelay_app</c>: the insert names every column and uses no RETURNING; every update is conditional on id and version,
/// sets only granted columns and uses no RETURNING; the two raw statements are exactly RS-38 and RS-39; nothing deletes.
/// </summary>
public sealed class ContactGeneratedSqlTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly CommandCapture _contacts = new();
    private ContactTestKit _kit = null!;

    public async ValueTask InitializeAsync() =>
        _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactGeneratedSqlTests),
            afterComposition: services => services.ConfigureDbContext<ContactsDbContext>(o => o.AddInterceptors(_contacts)));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [Fact]
    public async Task DB_GEN_01_contact_statements_stay_within_the_grants()
    {
        var (id, etag) = await _kit.ContactAsync(externalRef: "CRM-1");
        using (var updated = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Other", ["externalRef"] = null }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            etag = ETag(updated);
        }

        using (var archived = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        }

        using (var list = await _kit.ListAsync(_kit.Owner.Browser, "?archived=true&search=oth"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }

        var statements = _contacts.Commands.Where(static c => c.Contains("contacts.", StringComparison.Ordinal) || c.Contains("clock_timestamp", StringComparison.Ordinal))
            .ToList();
        Assert.DoesNotContain(statements, static s => s.Contains("RETURNING", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(statements, static s => s.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase));

        var insert = Assert.Single(statements, static s => s.Contains("INSERT INTO contacts.contacts", StringComparison.Ordinal));
        Assert.Contains("archived_at, created_at, display_name, email, email_normalized, external_ref, locale, search_key, type, updated_at, version, workspace_id", insert);

        var updates = statements.Where(static s => s.TrimStart().StartsWith("UPDATE contacts.contacts", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, updates.Count);
        Assert.All(updates, static u =>
        {
            Assert.Contains("c.id = @", u);
            Assert.Contains("c.version = @", u);
            Assert.Contains("c.workspace_id = @", u); // the EF tenant filter, over RLS
            Assert.DoesNotContain("created_at", u);
            Assert.DoesNotContain("SET \"id\"", u);
        });

        Assert.Contains(statements, static s => s.Contains("SELECT clock_timestamp()", StringComparison.Ordinal));
        Assert.Contains(statements, static s => s.Contains("FROM contacts.contacts WHERE workspace_id = @p0 AND id = @p1 FOR UPDATE", StringComparison.Ordinal));
        // EF Core escapes the search value itself and sends it as a parameter (`LIKE @name_contains`); SRCH-01 proves the
        // metacharacters stay literal. No search text is ever inlined into the statement.
        var listSql = Assert.Single(statements, static s => s.Contains("ORDER BY c.updated_at DESC, c.id DESC", StringComparison.Ordinal));
        Assert.Contains("c.search_key LIKE @", listSql);
        Assert.Contains("c.email_normalized LIKE @", listSql);
        Assert.DoesNotContain("oth", listSql, StringComparison.OrdinalIgnoreCase);
    }
}
