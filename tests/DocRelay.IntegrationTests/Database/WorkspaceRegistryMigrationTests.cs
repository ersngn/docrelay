using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Migrator;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// W00 migration lifecycle on a scratch database in the same container: bootstrap → migrate all → roll the
/// Workspaces module back to InitialSchema → migrate forward again. Runs serially, because bootstrap touches
/// cluster-wide role state.
/// </summary>
[Collection(RoleDriftCollection.Name)]
public sealed class WorkspaceRegistryMigrationTests(PostgresFixture db)
{
    [Fact]
    public async Task Registry_migration_applies_rolls_back_and_reapplies_cleanly_with_no_seed_rows()
    {
        var database = $"docrelay_w00_{Guid.NewGuid():N}"[..30];
        await AdminExecAsync(null, $"CREATE DATABASE {database}");
        try
        {
            await db.RunBootstrapAsync(database: database);
            var migrator = PostgresFixture.ForDatabase(db.MigratorConnectionString, database);
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);

            await AssertRegistryAsync(database, present: true);
            Assert.Equal(0L, await AdminCountAsync(database, "SELECT count(*) FROM workspace.workspaces"));

            // C01: contacts.contacts references the registry (ON DELETE RESTRICT), so Contacts returns to its schema-only
            // initial migration first; this also exercises the ContactDirectory Down on a disposable database.
            await using (var contacts = Module(migrator, "Contacts"))
            {
                var initial = contacts.Database.GetMigrations().First();
                await contacts.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await contacts.Database.GetAppliedMigrationsAsync(Ct));
            }

            // T02: the templates tables reference the registry too, so Templates returns to its schema-only initial migration
            // as well; this exercises the TemplateLibrary Down on a disposable database.
            await using (var templates = Module(migrator, "Templates"))
            {
                var initial = templates.Database.GetMigrations().First();
                await templates.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await templates.Database.GetAppliedMigrationsAsync(Ct));
            }

            // B01-T01: the billing tenant tables reference the registry, so Billing returns to its schema-only initial migration
            // as well; this exercises the BillingTrialsAndUsage Down (tables and seed) on a disposable database.
            await using (var billing = Module(migrator, "Billing"))
            {
                var initial = billing.Database.GetMigrations().First();
                await billing.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await billing.Database.GetAppliedMigrationsAsync(Ct));
                Assert.Equal(0L, await AdminCountAsync(database, "SELECT count(*) FROM pg_tables WHERE schemaname = 'billing' AND tablename <> '__ef_migrations_history'"));
            }

            // U01-T01: audit.audit_events references the registry, so Audit returns to its schema-only initial migration as well;
            // this exercises the AuditEvents Down (table, guard triggers and function) on a disposable database. Messaging below
            // also exercises the MessagingCatchUpAccess Down.
            await using (var audit = Module(migrator, "Audit"))
            {
                var initial = audit.Database.GetMigrations().First();
                await audit.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await audit.Database.GetAppliedMigrationsAsync(Ct));
                Assert.Equal(0L, await AdminCountAsync(database,
                    "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'audit' AND c.relname <> '__ef_migrations_history' AND c.relkind = 'r'"));
                Assert.Equal(0L, await AdminCountAsync(database, "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'audit'"));
            }

            // N01: the notification tables reference the registry, so Automation returns to its schema-only initial migration as well; this
            // exercises the Notifications Down on a disposable database.
            await using (var automation = Module(migrator, "Automation"))
            {
                var initial = automation.Database.GetMigrations().First();
                await automation.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await automation.Database.GetAppliedMigrationsAsync(Ct));
                Assert.Equal(0L, await AdminCountAsync(database, "SELECT count(*) FROM pg_tables WHERE schemaname = 'automation' AND tablename <> '__ef_migrations_history'"));
            }

            // Messaging (F04) references the registry with ON DELETE RESTRICT FKs, so it is rolled back first,
            // in reverse migration order.
            await using (var messaging = Module(migrator, "Messaging"))
            {
                await messaging.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, cancellationToken: Ct);
                Assert.Empty(await messaging.Database.GetAppliedMigrationsAsync(Ct));
            }

            await using (var context = Workspaces(migrator))
            {
                var initial = context.Database.GetMigrations().First();
                await context.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await context.Database.GetAppliedMigrationsAsync(Ct));
            }

            await AssertRegistryAsync(database, present: false);
            Assert.Equal(1L, await AdminCountAsync(database,
                $"SELECT count(*) FROM pg_namespace n WHERE n.nspname = 'workspace' AND has_schema_privilege('{DatabaseRoles.Runtime}', n.oid, 'USAGE')"));

            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var context = Workspaces(migrator))
            {
                Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
            }

            await AssertRegistryAsync(database, present: true);

            await using var admin = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
            await admin.OpenAsync(Ct);
            await using var transaction = await admin.BeginTransactionAsync(Ct);
            var violations = await CatalogInvariants.FindViolationsAsync(admin, transaction);
            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
            await transaction.RollbackAsync(Ct);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await AdminExecAsync(null, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    /// <summary>
    /// W01 forward-only migration: from a database at the merged baseline's Workspaces state (W00 registry, one pre-W01
    /// workspace row seeded by the administrator fixture), W01 applies, rolls back to exactly the W00 access state (no
    /// W01 tables, no control-plane schema USAGE, the registry SELECT-only for the runtime role with its single policy) and
    /// applies again, keeping the pre-existing row; the catalog invariants then hold.
    /// </summary>
    [Fact]
    public async Task W01_migration_upgrades_the_w00_state_rolls_back_to_it_exactly_and_reapplies()
    {
        var database = $"docrelay_w01_{Guid.NewGuid():N}"[..30];
        await AdminExecAsync(null, $"CREATE DATABASE {database}");
        try
        {
            await db.RunBootstrapAsync(database: database);
            var migrator = PostgresFixture.ForDatabase(db.MigratorConnectionString, database);
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);

            await using (var context = Workspaces(migrator))
            {
                await context.GetService<IMigrator>().MigrateAsync("20261129121732_WorkspaceRegistry", cancellationToken: Ct);
            }

            await AssertW00AccessStateAsync(database);
            var existing = Guid.CreateVersion7();
            await AdminExecAsync(database, $"""
                INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code)
                VALUES ('{existing}', 'Pre-W01 synthetic', 'pre-w01-{existing:N}', 'en', 'Etc/UTC', 'US', 'USD', 'unassigned')
                """);

            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var context = Workspaces(migrator))
            {
                Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
            }

            Assert.Equal(1L, await AdminCountAsync(database, $"SELECT count(*) FROM workspace.workspaces WHERE id = '{existing}'"));
            Assert.Equal(3L, await AdminCountAsync(database, """
                SELECT count(*) FROM pg_class WHERE oid IN (to_regclass('workspace.memberships'), to_regclass('workspace.settings'), to_regclass('workspace.creation_requests'))
                """));
            Assert.Equal(1L, await AdminCountAsync(database,
                $"SELECT count(*) FROM pg_namespace n WHERE n.nspname = 'workspace' AND has_schema_privilege('{DatabaseRoles.Control}', n.oid, 'USAGE')"));

            await using (var admin = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database)))
            {
                await admin.OpenAsync(Ct);
                await using var transaction = await admin.BeginTransactionAsync(Ct);
                var violations = await CatalogInvariants.FindViolationsAsync(admin, transaction);
                Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
                await transaction.RollbackAsync(Ct);
            }

            await AdminExecAsync(database, $"DELETE FROM workspace.workspaces WHERE id = '{existing}'");
            await using (var context = Workspaces(migrator))
            {
                await context.GetService<IMigrator>().MigrateAsync("20261129121732_WorkspaceRegistry", cancellationToken: Ct);
            }

            await AssertW00AccessStateAsync(database);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await AdminExecAsync(null, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private async Task AssertW00AccessStateAsync(string database)
    {
        Assert.Equal(0L, await AdminCountAsync(database, """
            SELECT count(*) FROM pg_class WHERE oid IN (to_regclass('workspace.memberships'), to_regclass('workspace.settings'), to_regclass('workspace.creation_requests'))
            """));
        Assert.Equal(1L, await AdminCountAsync(database, "SELECT count(*) FROM pg_policies WHERE schemaname = 'workspace' AND tablename = 'workspaces'"));
        Assert.Equal(0L, await AdminCountAsync(database,
            $"SELECT count(*) FROM pg_namespace n WHERE n.nspname = 'workspace' AND has_schema_privilege('{DatabaseRoles.Control}', n.oid, 'USAGE')"));
        Assert.Equal(1L, await AdminCountAsync(database, $"""
            SELECT count(*) FROM pg_class c WHERE c.oid = 'workspace.workspaces'::regclass
              AND has_table_privilege('{DatabaseRoles.Runtime}', c.oid, 'SELECT')
              AND NOT has_any_column_privilege('{DatabaseRoles.Runtime}', c.oid, 'INSERT, UPDATE')
              AND NOT has_any_column_privilege('{DatabaseRoles.Control}', c.oid, 'SELECT, INSERT, UPDATE')
            """));
    }

    private static WorkspacesDbContext Workspaces(string connectionString) => (WorkspacesDbContext)Module(connectionString, "Workspaces");

    private static DbContext Module(string connectionString, string module) =>
        MigrationRunner.Modules.Single(m => m.Module == module).CreateContext(connectionString);

    private async Task AssertRegistryAsync(string database, bool present)
    {
        var expected = present ? 1L : 0L;
        Assert.Equal(expected, await AdminCountAsync(database, "SELECT count(*) FROM pg_class WHERE oid = to_regclass('workspace.workspaces')"));
        Assert.Equal(expected, await AdminCountAsync(database, $"""
            SELECT count(*) FROM pg_policies
            WHERE schemaname = 'workspace' AND tablename = 'workspaces' AND policyname = 'tenant_scope'
              AND roles = ARRAY['{DatabaseRoles.Runtime}']::name[] AND cmd = 'ALL'
            """));
        if (present)
        {
            Assert.Equal(1L, await AdminCountAsync(database, $"""
                SELECT count(*) FROM pg_class c WHERE c.oid = 'workspace.workspaces'::regclass
                  AND c.relrowsecurity AND c.relforcerowsecurity
                  AND has_table_privilege('{DatabaseRoles.Runtime}', c.oid, 'SELECT')
                  AND NOT has_table_privilege('{DatabaseRoles.Runtime}', c.oid, 'INSERT')
                  AND NOT has_table_privilege('{DatabaseRoles.Runtime}', c.oid, 'UPDATE')
                  AND NOT has_table_privilege('{DatabaseRoles.Runtime}', c.oid, 'DELETE')
                """));
        }
    }

    private async Task<long> AdminCountAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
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
