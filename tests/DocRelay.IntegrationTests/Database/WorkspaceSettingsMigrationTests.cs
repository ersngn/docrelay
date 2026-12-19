using DocRelay.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// W02-T01 MIG-W (design W02.md §8; standards §9): the <c>WorkspaceSettings</c> migration's Down (development only) restores
/// exactly the W01 state (no reminder column, no CHECK, no runtime UPDATE on the registry or the settings); a database at the
/// W01 state with W01 rows then upgrades cleanly; the existing settings row gets a null reminder default and is otherwise
/// unchanged; every catalog invariant holds afterwards.
/// </summary>
[Collection(RoleDriftCollection.Name)]
public sealed class WorkspaceSettingsMigrationTests(PostgresFixture db)
{
    private const string W01Migration = "20261209170844_WorkspaceOnboarding";

    [Fact]
    public async Task MIG_W_down_restores_the_w01_state_and_an_upgrade_with_w01_rows_is_clean()
    {
        var database = $"docrelay_w02m_{Guid.NewGuid():N}"[..30];
        await AdminExecAsync(null, $"CREATE DATABASE {database}");
        try
        {
            await db.RunBootstrapAsync(database: database);
            var migrator = PostgresFixture.ForDatabase(db.MigratorConnectionString, database);
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);

            await using (var workspaces = Workspaces(migrator))
            {
                await workspaces.GetService<IMigrator>().MigrateAsync(W01Migration, cancellationToken: Ct);
                Assert.Equal(W01Migration, (await workspaces.Database.GetAppliedMigrationsAsync(Ct)).Last());
            }

            // The W01 state: no column, no CHECK, no runtime UPDATE on either table.
            Assert.Equal("0|0|0|0", await TextAsync(database, """
                SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid = 'workspace.settings'::regclass AND attname = 'default_reminder_policy_id' AND NOT attisdropped)
                       || '|' || (SELECT count(*) FROM pg_constraint WHERE conname = 'ck_settings_default_reminder_policy_id')
                       || '|' || has_any_column_privilege('docrelay_app', 'workspace.workspaces', 'UPDATE')::int
                       || '|' || has_any_column_privilege('docrelay_app', 'workspace.settings', 'UPDATE')::int
                """));

            var (workspace, settings) = await SeedW01RowsAsync(database);
            var before = await TextAsync(database, $"SELECT row_to_json(s)::text FROM workspace.settings s WHERE id = '{settings}'");

            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var workspaces = Workspaces(migrator))
            {
                Assert.Empty(await workspaces.Database.GetPendingMigrationsAsync(Ct));
            }

            // The existing row: unchanged apart from the new null column.
            var after = await TextAsync(database, $"SELECT (row_to_json(s)::jsonb - 'default_reminder_policy_id')::text FROM workspace.settings s WHERE id = '{settings}'");
            Assert.Equal(await TextAsync(database, $"SELECT '{before.Replace("'", "''", StringComparison.Ordinal)}'::jsonb::text"), after);
            Assert.Equal("t", await TextAsync(database, $"SELECT (default_reminder_policy_id IS NULL)::text::char FROM workspace.settings WHERE id = '{settings}'"));
            Assert.Equal("locale,name,time_zone,updated_at,version", await TextAsync(database, """
                SELECT string_agg(attname::text, ',' ORDER BY attname) FROM pg_attribute WHERE attrelid = 'workspace.workspaces'::regclass
                  AND attnum > 0 AND NOT attisdropped AND has_column_privilege('docrelay_app', 'workspace.workspaces', attname, 'UPDATE')
                """));
            Assert.NotEqual(Guid.Empty, workspace);

            await using var admin = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
            await admin.OpenAsync(Ct);
            await using var transaction = await admin.BeginTransactionAsync(Ct);
            var violations = await CatalogInvariants.FindViolationsAsync(admin, transaction);
            // PostgreSQL never reuses the attribute number of a dropped column: after Down and Up the reminder column is number
            // 12, not 11 as on a fresh install. That is the only permitted difference.
            Assert.Equal(
            [
                "workspace: reviewed column missing or altered [settings|11|default_reminder_policy_id|uuid|f|]",
                "workspace: unexpected or altered column [settings|12|default_reminder_policy_id|uuid|f|]",
            ], violations.Order(StringComparer.Ordinal).ToList());
            await transaction.RollbackAsync(Ct);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await AdminExecAsync(null, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private static DbContext Workspaces(string connectionString) =>
        MigrationRunner.Modules.Single(m => m.Module == "Workspaces").CreateContext(connectionString);

    private async Task<(Guid Workspace, Guid Settings)> SeedW01RowsAsync(string database)
    {
        var (workspace, settings) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL with generated ids
        await using var command = new NpgsqlCommand($"""
            INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code)
            VALUES ('{workspace}', 'Synthetic', 'synthetic-{workspace:N}', 'tr', 'Europe/Istanbul', 'TR', 'TRY', 'unassigned');
            INSERT INTO workspace.settings (id, workspace_id, default_access_policy, locale) VALUES ('{settings}', '{workspace}', 'email_otp', 'tr');
            """, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
        return (workspace, settings);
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
