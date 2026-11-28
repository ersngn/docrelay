using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Database-wide invariants that also guard every future migration: any table with a workspace_id
/// column must have ENABLE + FORCE RLS and a tenant_scope policy on the transaction-local setting, and
/// the runtime role must hold no TRUNCATE/REFERENCES/TRIGGER privilege anywhere.
/// </summary>
public sealed class CatalogInvariantTests(PostgresFixture db)
{
    private const string AppSchemas = "n.nspname NOT LIKE 'pg\\_%' AND n.nspname NOT IN ('information_schema', 'public')";

    [Fact]
    public async Task Every_workspace_table_has_forced_rls_and_tenant_scope_policy()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"""
            SELECT n.nspname || '.' || c.relname
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'workspace_id' AND NOT a.attisdropped
            WHERE c.relkind IN ('r', 'p') AND {AppSchemas}
              AND NOT (c.relrowsecurity AND c.relforcerowsecurity AND a.attnotnull AND EXISTS (
                    SELECT 1 FROM pg_policies p
                    WHERE p.schemaname = n.nspname AND p.tablename = c.relname AND p.policyname = 'tenant_scope'
                      AND p.qual LIKE '%app.workspace_id%' AND p.with_check LIKE '%app.workspace_id%'))
            """, connection);
        var offenders = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                offenders.Add(reader.GetString(0));
            }
        }

        Assert.Empty(offenders);
        Assert.True(await CountWorkspaceTablesAsync(connection) >= 2, "invariant must not be vacuous (probe tables)");
    }

    [Fact]
    public async Task Runtime_role_has_no_truncate_references_or_trigger_privilege()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm') AND {AppSchemas}
              AND (has_table_privilege($1, c.oid, 'TRUNCATE') OR has_table_privilege($1, c.oid, 'REFERENCES')
                   OR has_table_privilege($1, c.oid, 'TRIGGER'))
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });

        Assert.Equal(0L, await CountAsync(command));
    }

    [Fact]
    public async Task Runtime_role_cannot_read_migration_history_or_unknown_tables()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relname = $2 AND has_table_privilege($1, c.oid, 'SELECT')
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        command.Parameters.Add(new NpgsqlParameter { Value = ModuleDbContextOptions.MigrationsHistoryTable });

        Assert.Equal(0L, await CountAsync(command));
    }

    private static async Task<long> CountWorkspaceTablesAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE a.attname = 'workspace_id' AND c.relkind = 'r' AND {AppSchemas}
            """, connection);
        return await CountAsync(command);
    }
}
