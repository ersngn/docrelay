using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// ADR-015 Amendment A4.8: the reorganized <c>IdentityAccounts</c> migration rolls back with its frozen Down scripts to
/// exactly the F02 state of the identity schema, then re-applies cleanly and satisfies every catalog invariant again
/// (development rollback only; production never runs Down migrations).
/// </summary>
[Collection(RoleDriftCollection.Name)]
public sealed class IdentityMigrationRoundTripTests(PostgresFixture db)
{
    [Fact]
    public async Task Identity_accounts_migration_rolls_back_to_the_f02_state_and_reapplies_cleanly()
    {
        var database = $"docrelay_idrt_{Guid.NewGuid():N}"[..30];
        await AdminExecAsync(null, $"CREATE DATABASE {database}");
        try
        {
            await db.RunBootstrapAsync(database: database);
            var migrator = PostgresFixture.ForDatabase(db.MigratorConnectionString, database);
            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            Assert.Equal(1L, await CountAsync(database, "SELECT count(*) FROM pg_class WHERE oid = to_regclass('identity.outbound_messages')"));

            // W01's memberships and creation_requests reference identity.users (ON DELETE RESTRICT), so the Workspaces
            // module is first rolled back to the W00 registry, in reverse migration order.
            await using (var workspaces = MigrationRunner.Modules.Single(static m => m.Module == "Workspaces").CreateContext(migrator))
            {
                await workspaces.GetService<IMigrator>().MigrateAsync("20261129121732_WorkspaceRegistry", cancellationToken: Ct);
            }

            await using (var identity = Identity(migrator))
            {
                var initial = identity.Database.GetMigrations().First();
                await identity.GetService<IMigrator>().MigrateAsync(initial, cancellationToken: Ct);
                Assert.Equal([initial], await identity.Database.GetAppliedMigrationsAsync(Ct));
            }

            // The F02 state: the schema exists with runtime USAGE, but none of the I01-T01 objects or role access.
            Assert.Equal("", await NamesAsync(database, """
                SELECT coalesce(string_agg(c.relname, ',' ORDER BY c.relname), '') FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'identity' AND c.relkind IN ('r', 'i', 'S', 'v', 'm')
                  AND c.relname NOT IN ('__ef_migrations_history', 'PK___ef_migrations_history')
                """));
            Assert.Equal(0L, await CountAsync(database, "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'identity'"));
            Assert.Equal(1L, await CountAsync(database, $"""
                SELECT count(*) FROM pg_namespace n WHERE n.nspname = 'identity'
                  AND has_schema_privilege('{DatabaseRoles.Runtime}', n.oid, 'USAGE')
                  AND NOT has_schema_privilege('{DatabaseRoles.Control}', n.oid, 'USAGE')
                  AND NOT has_schema_privilege('{DatabaseRoles.Mailer}', n.oid, 'USAGE')
                """));

            await MigrationRunner.MigrateAllAsync(migrator, NullLogger.Instance, Ct);
            await using (var identity = Identity(migrator))
            {
                Assert.Empty(await identity.Database.GetPendingMigrationsAsync(Ct));
            }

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

    private static DbContext Identity(string connectionString) =>
        MigrationRunner.Modules.Single(m => m.Module == "Identity").CreateContext(connectionString);

    private async Task<long> CountAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string> NamesAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(PostgresFixture.ForDatabase(db.AdminConnectionString, database));
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return (string)(await command.ExecuteScalarAsync(Ct))!;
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
