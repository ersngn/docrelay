using DocRelay.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// T03-T01 MIG-1 (design T03 §9): the <c>TemplatePublishing</c> migration's Down (development only) restores exactly the T02
/// catalog (the draft-only update policy and grants, no name column, no guard triggers or functions); a database at the T02
/// state with T02 rows (an open draft with a field) then upgrades cleanly; every catalog invariant holds afterwards and the
/// T02 rows are unchanged.
/// </summary>
[Collection(RoleDriftCollection.Name)]
public sealed class TemplatePublishingMigrationTests(PostgresFixture db)
{
    private const string T02Migration = "20261214084337_TemplateLibrary";

    [Fact]
    public async Task MIG_1_down_restores_the_t02_catalog_and_an_upgrade_with_t02_rows_is_clean()
    {
        var database = $"docrelay_t03m_{Guid.NewGuid():N}"[..30];
        await AdminExecAsync(null, $"CREATE DATABASE {database}");
        try
        {
            await db.RunBootstrapAsync(database: database);
            var migrator = PostgresFixture.ForDatabase(db.MigratorConnectionString, database);
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);

            await using (var templates = Templates(migrator))
            {
                await templates.GetService<IMigrator>().MigrateAsync(T02Migration, cancellationToken: Ct);
                Assert.Equal(T02Migration, (await templates.Database.GetAppliedMigrationsAsync(Ct)).Last());
            }

            // The T02 state.
            Assert.Equal("version_update_draft_only", await TextAsync(database,
                "SELECT string_agg(polname, ',' ORDER BY polname) FROM pg_policy WHERE polrelid = 'templates.template_versions'::regclass AND polcmd = 'w'"));
            Assert.Equal("0|0|0|0", await TextAsync(database, """
                SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid = 'templates.template_versions'::regclass AND attname = 'name' AND NOT attisdropped)
                       || '|' || (SELECT count(*) FROM pg_trigger g JOIN pg_class c ON c.oid = g.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                                  WHERE n.nspname = 'templates' AND NOT g.tgisinternal)
                       || '|' || (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'templates')
                       || '|' || (SELECT count(*) FROM pg_policy WHERE polname = 'template_pointer_published')
                """));
            Assert.Equal("description,version", await TextAsync(database, """
                SELECT string_agg(attname::text, ',' ORDER BY attname) FROM pg_attribute WHERE attrelid = 'templates.template_versions'::regclass
                  AND attnum > 0 AND NOT attisdropped AND has_column_privilege('docrelay_app', 'templates.template_versions', attname, 'UPDATE')
                """));

            // T02 rows: a workspace, a draft template with one field.
            var ids = await SeedT02RowsAsync(database);

            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var templates = Templates(migrator))
            {
                Assert.Empty(await templates.Database.GetPendingMigrationsAsync(Ct));
            }

            Assert.Equal("draft|draft|1|", await TextAsync(database, $"""
                SELECT t.status || '|' || v.status || '|' || (SELECT count(*) FROM templates.template_fields f WHERE f.template_version_id = v.id) || '|' || coalesce(v.name, '')
                FROM templates.templates t JOIN templates.template_versions v ON v.template_id = t.id WHERE t.id = '{ids.Template}'
                """));

            await using var admin = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
            await admin.OpenAsync(Ct);
            await using var transaction = await admin.BeginTransactionAsync(Ct);
            var violations = await CatalogInvariants.FindViolationsAsync(admin, transaction);
            // PostgreSQL never reuses the attribute number of a dropped column: after Down and Up the name column is number 12,
            // not 11 as on a fresh install. That is the only permitted difference.
            Assert.Equal(
            [
                "templates: reviewed column missing or altered [template_versions|11|name|character varying(160)|f|]",
                "templates: unexpected or altered column [template_versions|12|name|character varying(160)|f|]",
            ], violations.Order(StringComparer.Ordinal).ToList());
            await transaction.RollbackAsync(Ct);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await AdminExecAsync(null, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private static DbContext Templates(string connectionString) =>
        MigrationRunner.Modules.Single(m => m.Module == "Templates").CreateContext(connectionString);

    private async Task<(Guid Workspace, Guid Template)> SeedT02RowsAsync(string database)
    {
        var (workspace, template, version) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL with generated ids
        await using var command = new NpgsqlCommand($"""
            INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code)
            VALUES ('{workspace}', 'Synthetic', 'synthetic-{workspace:N}', 'en', 'Etc/UTC', 'TR', 'TRY', 'unassigned');
            INSERT INTO templates.templates (id, workspace_id, name, status, current_published_version_id, version, created_at, updated_at)
            VALUES ('{template}', '{workspace}', 'T02 row', 'draft', NULL, 1, now(), now());
            INSERT INTO templates.template_versions (id, workspace_id, template_id, revision, status, published_at, configuration_version, version, description, created_at)
            VALUES ('{version}', '{workspace}', '{template}', 1, 'draft', NULL, 1, 1, NULL, now());
            INSERT INTO templates.template_fields (id, workspace_id, template_version_id, field_key, label, help_text, type, is_required, position, config, created_at)
            VALUES (gen_random_uuid(), '{workspace}', '{version}', 'k', 'Label', NULL, 'short_text', true, 0, jsonb_build_object('schemaVersion', 1), now());
            """, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
        return (workspace, template);
    }

    private async Task<string> TextAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return Convert.ToString(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private async Task AdminExecAsync(string? database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(CancellationToken.None);
#pragma warning disable CA2100 // test-only constant SQL; the database name is generated above
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
