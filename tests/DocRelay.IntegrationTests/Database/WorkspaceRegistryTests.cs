using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// W00 (ADR-015 §1) security and integrity tests for <c>workspace.workspaces</c>, run on PostgreSQL with the
/// real roles created by <c>bootstrap-roles.sql</c>. Settings are set directly with <c>set_config</c> to
/// simulate SQL injection or a misused connection. ADR-015 §10 tests owned by W00 are tagged §10.N.
/// Registry rows are seeded only through the test container's administrator connection (test fixture only).
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class WorkspaceRegistryTests(PostgresFixture db) : IAsyncLifetime
{
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly Guid _wb = Guid.CreateVersion7();

    public async ValueTask InitializeAsync()
    {
        await SeedRegistryAsync(_wa);
        await SeedRegistryAsync(_wb);
    }

    /// <summary>Seeded rows are removed so later suites that count registry rows see no residue.</summary>
    public async ValueTask DisposeAsync()
    {
        await using var connection = await AdminAsync();
        await using var command = new NpgsqlCommand("DELETE FROM workspace.workspaces WHERE id = ANY ($1)", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = new[] { _wa, _wb } });
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    // ---------- §10.5 (registry part): policy shape ----------

    [Fact]
    public async Task S10_5_tenant_scope_on_the_registry_applies_only_to_the_runtime_role()
    {
        await using var connection = await AdminAsync();
        await using var command = new NpgsqlCommand("""
            SELECT policyname, permissive, cmd, roles::text[], qual, with_check
            FROM pg_policies WHERE schemaname = 'workspace' AND tablename = 'workspaces' AND policyname = 'tenant_scope'
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(TenantCatalogExpectation.PolicyName, reader.GetString(0));
        Assert.Equal("PERMISSIVE", reader.GetString(1));
        Assert.Equal("ALL", reader.GetString(2));
        Assert.Equal([DatabaseRoles.Runtime], reader.GetFieldValue<string[]>(3));
        var qual = reader.GetString(4);
        var check = reader.GetString(5);
        Assert.False(await reader.ReadAsync(Ct), "exactly one tenant_scope policy expected on workspace.workspaces");
        await reader.DisposeAsync();

        // Exact expression: PostgreSQL's deparse of the canonical registry expression, taken from the F02
        // probe registry, whose policy is written by the tests themselves (so "… OR true" would fail).
        await using var canonical = new NpgsqlCommand(
            "SELECT qual FROM pg_policies WHERE schemaname = $1 AND tablename = 'workspaces' AND policyname = 'tenant_scope'", connection);
        canonical.Parameters.Add(new NpgsqlParameter { Value = ProbeSchema.Schema });
        var expected = (string)(await canonical.ExecuteScalarAsync(Ct))!;
        Assert.Equal(expected, qual);
        Assert.Equal(expected, check);
    }

    [Fact]
    public async Task Registry_has_enable_and_force_rls_and_no_table_level_runtime_write_grant()
    {
        await using var connection = await AdminAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   has_table_privilege($1, c.oid, 'SELECT'), has_table_privilege($1, c.oid, 'INSERT'),
                   has_table_privilege($1, c.oid, 'UPDATE'), has_table_privilege($1, c.oid, 'DELETE'),
                   has_table_privilege($1, c.oid, 'TRUNCATE'), has_table_privilege($1, c.oid, 'REFERENCES'),
                   has_table_privilege($1, c.oid, 'TRIGGER'), has_table_privilege('public', c.oid, 'SELECT'),
                   pg_get_userbyid(c.relowner)
            FROM pg_class c WHERE c.oid = 'workspace.workspaces'::regclass
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        Assert.True(reader.GetBoolean(0), "RLS enabled");
        Assert.True(reader.GetBoolean(1), "RLS forced");
        Assert.True(reader.GetBoolean(2), "runtime SELECT");
        for (var i = 3; i <= 9; i++)
        {
            Assert.False(reader.GetBoolean(i), $"unexpected privilege column {i}");
        }

        Assert.Equal(DatabaseRoles.Migrator, reader.GetString(10));
        await reader.DisposeAsync();

        // W01 (ADR-015 A9 R6): INSERT exactly on the creation columns; never on the verification time, version or timestamps.
        await using var columns = new NpgsqlCommand("""
            SELECT string_agg(a.attname, ',' ORDER BY a.attnum)
            FROM pg_attribute a
            WHERE a.attrelid = 'workspace.workspaces'::regclass AND a.attnum > 0 AND NOT a.attisdropped
              AND has_column_privilege($1, a.attrelid, a.attnum, 'INSERT')
            """, connection);
        columns.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        Assert.Equal("id,name,slug,status,locale,time_zone,billing_country,currency,region_code", (string?)await columns.ExecuteScalarAsync(Ct));
    }

    // ---------- §10.11: runtime role sees only its scope; writes are denied ----------

    [Fact]
    public async Task S10_11_runtime_role_with_scope_sees_only_that_registry_row()
    {
        Assert.Equal([_wa], await RuntimeVisibleIdsAsync(_wa.ToString()));
        Assert.Equal([_wb], await RuntimeVisibleIdsAsync(_wb.ToString()));
    }

    [Theory]
    [InlineData("UPDATE workspace.workspaces SET billing_country = 'US' WHERE id = $1")]
    [InlineData("UPDATE workspace.workspaces SET currency = 'USD' WHERE id = $1")]
    [InlineData("UPDATE workspace.workspaces SET country_verified_at = now() WHERE id = $1")]
    [InlineData("UPDATE workspace.workspaces SET slug = 'changed' WHERE id = $1")]
    [InlineData("UPDATE workspace.workspaces SET status = 'deleted' WHERE id = $1")]
    [InlineData("UPDATE workspace.workspaces SET region_code = 'eu' WHERE id = $1")]
    [InlineData("DELETE FROM workspace.workspaces WHERE id = $1")]
    public async Task S10_11_runtime_role_cannot_update_restricted_registry_columns_or_delete_the_registry(string sql)
    {
        // W00 granted SELECT only; W01 adds the column-level INSERT of the creation columns (ADR-015 A9 R6), whose WITH CHECK
        // half of §10.11 is tested in WorkspaceDatabaseSecurityTests. W02 (ADR-023, OD-W02-7) grants UPDATE of name, locale,
        // time_zone, version and updated_at only (its behaviour: WorkspaceSettingsDatabaseTests); every other column, and DELETE
        // for any runtime role, stays refused.
        await using var connection = new NpgsqlConnection(db.RuntimeConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await SetAsync(connection, transaction, TenantCatalogExpectation.WorkspaceSetting, _wa.ToString());
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = _wa });

        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    // ---------- §10.12: no scope, no rows ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task S10_12_runtime_role_without_scope_sees_no_registry_rows(string? setting)
    {
        Assert.Empty(await RuntimeVisibleIdsAsync(setting));
    }

    [Fact]
    public async Task Policy_does_not_apply_to_other_roles_even_with_a_scope_set()
    {
        // tenant_scope is TO docrelay_app only. The owner (migrator) has FORCE RLS and no applicable policy,
        // so a deliberately set app.workspace_id grants it nothing: zero rows, writes rejected by RLS.
        await using var connection = new NpgsqlConnection(db.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await SetAsync(connection, transaction, TenantCatalogExpectation.WorkspaceSetting, _wa.ToString());

        await using (var count = new NpgsqlCommand("SELECT count(*) FROM workspace.workspaces", connection, transaction))
        {
            Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture));
        }

        await using var insert = new NpgsqlCommand(
            "INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code) VALUES ($1, 'x', $2, 'en', 'UTC', 'TR', 'TRY', 'eu')",
            connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter { Value = _wa });
        insert.Parameters.Add(new NpgsqlParameter { Value = "slug-" + Guid.NewGuid().ToString("N") });
        var error = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync(Ct));
        Assert.Equal("42501", error.SqlState); // new row violates row-level security policy
    }

    // ---------- EF layer: named filter + RLS, fail closed ----------

    [Fact]
    public async Task Ef_registry_query_is_scoped_by_filter_and_by_rls()
    {
        await using var services = RuntimeServices();

        var filtered = await InRegistryScopeAsync(services, _wa, (ctx, ct) => ctx.Registry.Select(r => r.Id).ToListAsync(ct));
        var unfiltered = await InRegistryScopeAsync(services, _wa, (ctx, ct) => ctx.Registry.IgnoreQueryFilters().Select(r => r.Id).ToListAsync(ct));
        var row = await InRegistryScopeAsync(services, _wa, (ctx, ct) => ctx.Registry.SingleAsync(ct));

        Assert.Equal([_wa], filtered);
        Assert.Equal([_wa], unfiltered); // RLS holds even when the EF filter is bypassed
        Assert.Equal(WorkspaceRegistryStatus.Active, row.Status);
        Assert.Equal(1L, row.Version);
    }

    [Fact]
    public async Task Ef_registry_query_without_scope_fails_closed()
    {
        await using var services = RuntimeServices();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<WorkspacesDbContext>();

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => context.Registry.ToListAsync(Ct));
    }

    // ---------- §10.14 (registry part): pooled connection reuse ----------

    [Fact]
    public async Task S10_14_pooled_connection_switches_A_then_B_then_none_without_registry_leakage()
    {
        await using var services = RuntimeServices(csb =>
        {
            csb.MaxPoolSize = 1;
            csb.MinPoolSize = 0;
        });

        var a = await InRegistryScopeAsync(services, _wa, ReadAsync);
        var b = await InRegistryScopeAsync(services, _wb, ReadAsync);
        await using var raw = await services.GetRequiredService<RuntimeDataSource>().DataSource.OpenConnectionAsync(Ct);
        long pidNone, visibleNone;
        string? settingNone;
        await using (var command = new NpgsqlCommand(
            "SELECT pg_backend_pid(), current_setting('app.workspace_id', true), (SELECT count(*) FROM workspace.workspaces)", raw))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            await reader.ReadAsync(Ct);
            pidNone = reader.GetInt32(0);
            settingNone = reader.IsDBNull(1) ? null : reader.GetString(1);
            visibleNone = reader.GetInt64(2);
        }

        Assert.Equal(a.Pid, b.Pid);
        Assert.Equal(a.Pid, pidNone);
        Assert.Equal([_wa], a.Ids);
        Assert.Equal([_wb], b.Ids);
        Assert.True(string.IsNullOrEmpty(settingNone), $"setting leaked: '{settingNone}'");
        Assert.Equal(0L, visibleNone);

        static async Task<(int Pid, List<Guid> Ids)> ReadAsync(WorkspacesDbContext ctx, CancellationToken ct)
        {
            var pid = await ctx.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(ct);
            return (pid, await ctx.Registry.Select(r => r.Id).ToListAsync(ct));
        }
    }

    // ---------- Database Design constraints and the UUIDv7 policy ----------

    public static TheoryData<string, string, string> ConstraintViolations => new()
    {
        { "uuid v4 id", "id", "ck_workspaces_id_uuidv7" },
        { "max uuid (non-RFC variant)", "max", "ck_workspaces_id_uuidv7" },
        { "v7-looking id with the wrong variant", "variant", "ck_workspaces_id_uuidv7" },
        { "empty id", "empty", "ck_workspaces_id_not_empty" },
        { "unknown status", "status", "ck_workspaces_status" },
        { "zero version", "version", "ck_workspaces_version" },
        { "duplicate slug", "slug", "uq_workspaces_slug" },
    };

    [Theory]
    [MemberData(nameof(ConstraintViolations))]
    public async Task Database_constraints_reject_invalid_registry_rows(string label, string fault, string constraint)
    {
        var id = fault switch
        {
            "id" => Guid.NewGuid(),
            "empty" => Guid.Empty,
            "max" => Guid.AllBitsSet,
            // Version nibble 7, variant nibble 'c' (Microsoft, not RFC 9562): uuid_extract_version() is NULL.
            "variant" => Guid.Parse(Guid.CreateVersion7().ToString("D")[..19] + "c" + Guid.CreateVersion7().ToString("D")[20..]),
            _ => Guid.CreateVersion7(),
        };
        var slug = fault == "slug" ? await SlugOfAsync(_wa) : "slug-" + Guid.NewGuid().ToString("N");
        var status = fault == "status" ? "archived" : "active";
        var version = fault == "version" ? 0L : 1L;

        var error = await Assert.ThrowsAsync<PostgresException>(() => InsertAsAdminAsync(id, slug, status, version));

        Assert.True(error.ConstraintName == constraint, $"{label}: expected {constraint}, got {error.ConstraintName} ({error.SqlState})");
    }

    [Theory]
    [InlineData("billing_country", "TUR")]
    [InlineData("currency", "TRYX")]
    [InlineData("name", null)]
    public async Task Column_types_and_nullability_match_database_design(string column, string? value)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = Guid.CreateVersion7(),
            ["name"] = "n",
            ["slug"] = "slug-" + Guid.NewGuid().ToString("N"),
            ["locale"] = "en",
            ["time_zone"] = "UTC",
            ["billing_country"] = "TR",
            ["currency"] = "TRY",
            ["region_code"] = "eu",
        };
        values[column] = (object?)value ?? DBNull.Value;
        var columns = values.Keys.ToList();

        await using var connection = await AdminAsync();
#pragma warning disable CA2100 // test-only: column names are the fixed keys above; values are bind parameters
        await using var command = new NpgsqlCommand(
            $"INSERT INTO workspace.workspaces ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select((_, i) => $"${i + 1}"))})",
            connection);
#pragma warning restore CA2100
        foreach (var name in columns)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = values[name] });
        }

        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Contains(error.SqlState, new[] { PostgresErrorCodes.StringDataRightTruncation, PostgresErrorCodes.NotNullViolation });
    }

    // ---------- Registry FK infrastructure ----------

    [Fact]
    public async Task Registry_foreign_key_rejects_unknown_workspaces_and_restricts_registry_deletes()
    {
        await using var connection = await AdminAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await ExecAsync(connection, transaction, string.Join('\n',
            "CREATE SCHEMA w00_fk_probe;",
            "CREATE TABLE w00_fk_probe.items (id uuid PRIMARY KEY, workspace_id uuid NOT NULL, UNIQUE (workspace_id, id));",
            TenantCatalogExpectation.RegistryForeignKeyDdl("w00_fk_probe", "items")));

        await ExecAsync(connection, transaction, "SAVEPOINT known;");
        await ExecAsync(connection, transaction, "INSERT INTO w00_fk_probe.items VALUES ($1, $2);", Guid.CreateVersion7(), _wa);

        await ExecAsync(connection, transaction, "SAVEPOINT unknown;");
        var unknown = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, transaction, "INSERT INTO w00_fk_probe.items VALUES ($1, $2);", Guid.CreateVersion7(), Guid.CreateVersion7()));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, unknown.SqlState);
        Assert.Equal("fk_items_workspace", unknown.ConstraintName);
        await ExecAsync(connection, transaction, "ROLLBACK TO SAVEPOINT unknown;");

        var restricted = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, transaction, "DELETE FROM workspace.workspaces WHERE id = $1;", _wa));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, restricted.SqlState);

        await transaction.RollbackAsync(Ct);
    }

    // ---------- helpers ----------

    private ServiceProvider RuntimeServices(Action<NpgsqlConnectionStringBuilder>? configure = null) =>
        db.CreateRuntimeServices(configure, s => s.AddTenantDbContext<WorkspacesDbContext>(WorkspacesDbContext.SchemaName));

    private static async Task<T> InRegistryScopeAsync<T>(ServiceProvider services, Guid workspace, Func<WorkspacesDbContext, CancellationToken, Task<T>> work)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
        var context = scope.ServiceProvider.GetRequiredService<WorkspacesDbContext>();
        return await context.ExecuteInTenantTransactionAsync(ct => work(context, ct), Ct);
    }

    private async Task<List<Guid>> RuntimeVisibleIdsAsync(string? setting)
    {
        await using var connection = new NpgsqlConnection(db.RuntimeConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        if (setting is not null)
        {
            await SetAsync(connection, transaction, TenantCatalogExpectation.WorkspaceSetting, setting);
        }

        await using var command = new NpgsqlCommand("SELECT id FROM workspace.workspaces WHERE id = ANY ($1)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = new[] { _wa, _wb } });
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<NpgsqlConnection> AdminAsync()
    {
        var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private async Task SeedRegistryAsync(Guid id) =>
        await InsertAsAdminAsync(id, "slug-" + id.ToString("N"), "active", 1);

    private async Task InsertAsAdminAsync(Guid id, string slug, string status, long version)
    {
        await using var connection = await AdminAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO workspace.workspaces (id, name, slug, status, locale, time_zone, billing_country, currency, region_code, version)
            VALUES ($1, 'Synthetic workspace', $2, $3, 'en', 'UTC', 'TR', 'TRY', 'eu', $4)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = slug });
        command.Parameters.Add(new NpgsqlParameter { Value = status });
        command.Parameters.Add(new NpgsqlParameter { Value = version });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<string> SlugOfAsync(Guid id)
    {
        await using var connection = await AdminAsync();
        await using var command = new NpgsqlCommand("SELECT slug FROM workspace.workspaces WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task SetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, string value)
    {
        await using var command = new NpgsqlCommand("SELECT set_config($1, $2, true)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = name });
        command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] values)
    {
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }
}
