using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Database-wide tenant invariants evaluated from pg_catalog. They guard every future migration:
/// <list type="number">
/// <item>Any table the runtime role can touch, and any table with workspace_id, has RLS ENABLED + FORCED
/// (unless listed in <see cref="GlobalTablesWithoutRls"/> after review).</item>
/// <item>An RLS table has exactly one policy: <c>tenant_scope</c>, PERMISSIVE, FOR ALL, TO PUBLIC, whose
/// USING and WITH CHECK equal the canonical expression (workspace_id, or id for a registry table).</item>
/// <item>workspace_id is NOT NULL and the table has UNIQUE (workspace_id, id).</item>
/// <item>A foreign key between two workspace tables includes workspace_id on both sides (composite key).</item>
/// </list>
/// The canonical expressions come from PostgreSQL's own deparse of <see cref="TenantSql"/> output, so
/// the comparison is exact rather than a text search.
/// </summary>
internal static class CatalogInvariants
{
    /// <summary>Reviewed global (non-tenant) tables the runtime role may read without RLS. Empty in F02.</summary>
    public static readonly IReadOnlySet<string> GlobalTablesWithoutRls = new HashSet<string>(StringComparer.Ordinal);

    private const string AppSchemaFilter = "n.nspname NOT LIKE 'pg\\_%' AND n.nspname <> 'information_schema'";

    private sealed record TableFacts(uint Oid, string Name, bool Rls, bool Force, bool HasWorkspaceId,
        bool WorkspaceIdNotNull, bool HasId, bool HasTenantUnique, bool RuntimeAccess);

    private sealed record PolicyFacts(uint Table, string Name, bool Permissive, string Command, bool ToPublic, string? Using, string? Check);

    public static async Task<List<string>> FindViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var (tenantExpression, registryExpression) = await CanonicalExpressionsAsync(connection, transaction);
        var tables = await TablesAsync(connection, transaction);
        var policies = await PoliciesAsync(connection, transaction);
        var violations = new List<string>();

        foreach (var t in tables)
        {
            var policiesOnTable = policies.Where(p => p.Table == t.Oid).ToList();

            if ((t.RuntimeAccess || t.HasWorkspaceId) && !(t.Rls && t.Force) && !GlobalTablesWithoutRls.Contains(t.Name))
            {
                violations.Add($"{t.Name}: RLS must be ENABLED and FORCED");
            }

            if (t.HasWorkspaceId && !t.WorkspaceIdNotNull)
            {
                violations.Add($"{t.Name}: workspace_id must be NOT NULL");
            }

            if (t.HasWorkspaceId && t.HasId && !t.HasTenantUnique)
            {
                violations.Add($"{t.Name}: missing UNIQUE (workspace_id, id)");
            }

            if (t.Rls || policiesOnTable.Count > 0)
            {
                var expected = t.HasWorkspaceId ? tenantExpression : registryExpression;
                if (policiesOnTable.Count != 1)
                {
                    violations.Add($"{t.Name}: must have exactly one policy (found {policiesOnTable.Count})");
                }

                foreach (var p in policiesOnTable.Where(p => !(p.Name == TenantSql.PolicyName && p.Permissive && p.Command == "*"
                             && p.ToPublic && p.Using == expected && p.Check == expected)))
                {
                    violations.Add($"{t.Name}: policy {p.Name} is not the canonical tenant_scope policy");
                }
            }
        }

        violations.AddRange(await NonCompositeTenantForeignKeysAsync(connection, transaction));
        return violations;
    }

    private static async Task<(string Tenant, string Registry)> CanonicalExpressionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var sql = string.Join('\n',
            "SAVEPOINT canonical;",
            "CREATE SCHEMA invariant_canonical;",
            "CREATE TABLE invariant_canonical.tenant_row (id uuid, workspace_id uuid);",
            "CREATE TABLE invariant_canonical.registry_row (id uuid);",
            TenantSql.EnableTenantRowLevelSecurity("invariant_canonical", "tenant_row"),
            TenantSql.EnableRegistryRowLevelSecurity("invariant_canonical", "registry_row"));
        await ExecuteAsync(connection, transaction, sql);

        await using var read = new NpgsqlCommand("""
            SELECT max(pg_get_expr(p.polqual, p.polrelid)) FILTER (WHERE c.relname = 'tenant_row'),
                   max(pg_get_expr(p.polqual, p.polrelid)) FILTER (WHERE c.relname = 'registry_row')
            FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'invariant_canonical'
            """, connection, transaction);
        string tenant, registry;
        await using (var reader = await read.ExecuteReaderAsync(Ct))
        {
            await reader.ReadAsync(Ct);
            tenant = reader.GetString(0);
            registry = reader.GetString(1);
        }

        await ExecuteAsync(connection, transaction, "ROLLBACK TO SAVEPOINT canonical;");
        return (tenant, registry);
    }

    private static async Task<List<TableFacts>> TablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT c.oid, n.nspname || '.' || c.relname, c.relrowsecurity, c.relforcerowsecurity,
                   ws.attnum IS NOT NULL, coalesce(ws.attnotnull, false), idc.attnum IS NOT NULL,
                   EXISTS (SELECT 1 FROM pg_index i
                           WHERE i.indrelid = c.oid AND i.indisunique AND i.indnkeyatts = 2
                             AND i.indkey[0] = ws.attnum AND i.indkey[1] = idc.attnum),
                   has_table_privilege($1, c.oid, 'SELECT') OR has_table_privilege($1, c.oid, 'INSERT')
                     OR has_table_privilege($1, c.oid, 'UPDATE') OR has_table_privilege($1, c.oid, 'DELETE')
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attribute ws ON ws.attrelid = c.oid AND ws.attname = 'workspace_id' AND NOT ws.attisdropped
            LEFT JOIN pg_attribute idc ON idc.attrelid = c.oid AND idc.attname = 'id' AND NOT idc.attisdropped
            WHERE c.relkind IN ('r', 'p') AND {AppSchemaFilter} AND c.relname <> $2
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        command.Parameters.Add(new NpgsqlParameter { Value = ModuleDbContextOptions.MigrationsHistoryTable });
        var result = new List<TableFacts>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(new TableFacts(reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetBoolean(4), reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8)));
        }

        return result;
    }

    private static async Task<List<PolicyFacts>> PoliciesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("""
            SELECT p.polrelid, p.polname, p.polpermissive, p.polcmd::text, p.polroles = '{0}'::oid[],
                   pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)
            FROM pg_policy p
            """, connection, transaction);
        var result = new List<PolicyFacts>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(new PolicyFacts(reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3),
                reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return result;
    }

    private static async Task<List<string>> NonCompositeTenantForeignKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        // For every FK between two tables that both carry workspace_id, workspace_id must be a key column
        // on both sides at the same position.
        await using var command = new NpgsqlCommand($"""
            SELECT n.nspname || '.' || c.relname || ': foreign key ' || k.conname || ' must include workspace_id on both sides'
            FROM pg_constraint k
            JOIN pg_class c ON c.oid = k.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute cw ON cw.attrelid = k.conrelid AND cw.attname = 'workspace_id' AND NOT cw.attisdropped
            JOIN pg_attribute pw ON pw.attrelid = k.confrelid AND pw.attname = 'workspace_id' AND NOT pw.attisdropped
            WHERE k.contype = 'f' AND {AppSchemaFilter}
              AND NOT EXISTS (SELECT 1 FROM generate_subscripts(k.conkey, 1) s
                              WHERE k.conkey[s] = cw.attnum AND k.confkey[s] = pw.attnum)
            """, connection, transaction);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
#pragma warning disable CA2100 // test-only SQL built from validated TenantSql output
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }
}
