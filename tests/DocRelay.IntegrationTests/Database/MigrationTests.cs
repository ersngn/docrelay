using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>F02-T01: module schema migrations run by the migrator (DDL) role only.</summary>
public sealed class MigrationTests(PostgresFixture db)
{
    public static TheoryData<string> Schemas() => new(MigrationRunner.Modules.Select(m => m.Schema));

    [Fact]
    public void First_run_applied_an_initial_migration_for_every_module()
    {
        Assert.Equal(MigrationRunner.Modules.Select(m => m.Module), db.FirstMigrationRun.Select(r => r.Module));
        Assert.All(db.FirstMigrationRun, r => Assert.NotEmpty(r.Applied));
    }

    [Theory]
    [MemberData(nameof(Schemas))]
    public async Task Module_schema_is_owned_by_migrator_usable_but_not_writable_by_runtime(string schema)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT pg_get_userbyid(n.nspowner),
                   has_schema_privilege($2, n.oid, 'USAGE'),
                   has_schema_privilege($2, n.oid, 'CREATE'),
                   has_schema_privilege('public', n.oid, 'USAGE'),
                   to_regclass(format('%I.%I', n.nspname, $3)) IS NOT NULL
            FROM pg_namespace n WHERE n.nspname = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        command.Parameters.Add(new NpgsqlParameter { Value = ModuleDbContextOptions.MigrationsHistoryTable });
        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.True(await reader.ReadAsync(Ct), $"schema {schema} missing");
        Assert.Equal(DatabaseRoles.Migrator, reader.GetString(0));
        // ADR-015 I01-T01 amendment (owner decision D1): the runtime role has no identity access, not even USAGE;
        // the identity schema is used by docrelay_control and docrelay_mailer only (IdentityDatabaseSecurityTests).
        Assert.Equal(schema != "identity", reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2), "runtime CREATE");
        Assert.False(reader.GetBoolean(3), "PUBLIC USAGE");
        Assert.True(reader.GetBoolean(4), "per-module history table");
    }

    [Fact]
    public async Task Migrations_are_idempotent_and_leave_nothing_pending()
    {
        var second = await MigrationRunner.MigrateAllAsync(db.MigratorConnectionString, NullLogger.Instance, Ct);

        Assert.All(second, r => Assert.Empty(r.Applied));
        foreach (var module in MigrationRunner.Modules)
        {
            await using var context = module.CreateContext(db.MigratorConnectionString);
            Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
        }
    }
}
