using System.Text;
using System.Text.RegularExpressions;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

[Flags]
public enum RuntimePrivileges
{
    None = 0,
    Select = 1,
    Insert = 2,
    Update = 4,
    Delete = 8,
    ReadWrite = Select | Insert | Update | Delete,
}

/// <summary>
/// SQL for module schemas, tenant row-level security and runtime grants, in the form defined by
/// <c>docs/database/schema.reference.sql</c>. Migrations call these through
/// <see cref="TenantMigrationBuilderExtensions"/> so every tenant table follows one reviewed pattern.
/// Identifiers are validated, never interpolated raw.
/// </summary>
public static partial class TenantSql
{
    /// <summary>Transaction-local setting carrying the verified workspace id.</summary>
    public const string WorkspaceSetting = "app.workspace_id";

    public const string PolicyName = "tenant_scope";

    public const string WorkspaceIdColumn = "workspace_id";

    /// <summary>Unset or empty setting yields NULL, which matches no row (fail closed).</summary>
    public const string CurrentWorkspaceExpression = "NULLIF(current_setting('app.workspace_id', true), '')::uuid";

    public static string CreateModuleSchema(string schema)
    {
        var s = Identifier(schema);
        return $"""
            CREATE SCHEMA IF NOT EXISTS {s};
            REVOKE ALL ON SCHEMA {s} FROM PUBLIC;
            GRANT USAGE ON SCHEMA {s} TO {Identifier(DatabaseRoles.Runtime)};
            """;
    }

    /// <summary>Reverse of <see cref="CreateModuleSchema"/>; the schema itself stays (it holds the module's migration history).</summary>
    public static string RevokeModuleSchemaAccess(string schema) =>
        $"REVOKE USAGE ON SCHEMA {Identifier(schema)} FROM {Identifier(DatabaseRoles.Runtime)};";

    /// <summary>Tenant row table: rows visible and writable only for the current workspace.</summary>
    public static string EnableTenantRowLevelSecurity(string schema, string table, string workspaceColumn = WorkspaceIdColumn) =>
        EnableRowLevelSecurity(schema, table, workspaceColumn);

    /// <summary>Workspace registry table: the row whose id equals the current workspace.</summary>
    public static string EnableRegistryRowLevelSecurity(string schema, string table) =>
        EnableRowLevelSecurity(schema, table, "id");

    /// <summary>
    /// The product workspace registry and memberships (ADR-015 §3), where a non-tenant role (the control
    /// plane) will also hold privileges. PERMISSIVE policies combine with OR, so <c>tenant_scope</c> on these
    /// tables applies <b>only</b> to the runtime role, never <c>TO PUBLIC</c>. No other table may use this form.
    /// </summary>
    public static IReadOnlySet<string> RuntimeOnlyPolicyTables { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "workspace.workspaces", "workspace.memberships" };

    /// <summary>
    /// Registry RLS for <c>workspace.workspaces</c>: <c>tenant_scope</c> on <c>id</c>, restricted to
    /// <see cref="DatabaseRoles.Runtime"/> (ADR-015 §1/§3).
    /// </summary>
    public static string EnableRuntimeOnlyRegistryRowLevelSecurity(string schema, string table)
    {
        if (!RuntimeOnlyPolicyTables.Contains($"{schema}.{table}"))
        {
            throw new ArgumentException($"{schema}.{table} is not an approved runtime-only policy table (ADR-015 §3).", nameof(table));
        }

        return EnableRowLevelSecurity(schema, table, "id", DatabaseRoles.Runtime);
    }

    /// <summary>The product workspace registry every tenant table references (ADR-015 §1).</summary>
    public const string RegistrySchema = "workspace";

    public const string RegistryTable = "workspaces";

    /// <summary>
    /// <c>FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces (id) ON DELETE RESTRICT</c>, required on
    /// every tenant table (Database Design §08 "registry FK workspace_id"; catalog-tested).
    /// </summary>
    public static string AddWorkspaceRegistryForeignKey(string schema, string table, string workspaceColumn = WorkspaceIdColumn)
    {
        var constraint = Identifier(TruncateIdentifier($"fk_{table}_workspace"));
        return $"ALTER TABLE {Qualified(schema, table)} ADD CONSTRAINT {constraint} FOREIGN KEY ({Identifier(workspaceColumn)}) " +
            $"REFERENCES {Qualified(RegistrySchema, RegistryTable)} (\"id\") ON DELETE RESTRICT;";
    }

    public static string GrantRuntimeAccess(string schema, string table, RuntimePrivileges privileges)
    {
        if ((privileges & RuntimePrivileges.ReadWrite) == RuntimePrivileges.None)
        {
            throw new ArgumentOutOfRangeException(nameof(privileges), "At least one DML privilege is required.");
        }

        var list = new List<string>(4);
        if (privileges.HasFlag(RuntimePrivileges.Select)) list.Add("SELECT");
        if (privileges.HasFlag(RuntimePrivileges.Insert)) list.Add("INSERT");
        if (privileges.HasFlag(RuntimePrivileges.Update)) list.Add("UPDATE");
        if (privileges.HasFlag(RuntimePrivileges.Delete)) list.Add("DELETE");

        return $"GRANT {string.Join(", ", list)} ON TABLE {Qualified(schema, table)} TO {Identifier(DatabaseRoles.Runtime)};";
    }

    /// <summary>Validates and double-quotes a lowercase PostgreSQL identifier.</summary>
    public static string Identifier(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!SafeIdentifier().IsMatch(name) || name.StartsWith("pg_", StringComparison.Ordinal)
            || ReservedNames.Contains(name) || Encoding.UTF8.GetByteCount(name) > 63)
        {
            throw new ArgumentException(
                $"'{name}' is not an allowed identifier (lowercase [a-z_][a-z0-9_]*, max 63 bytes, no pg_ prefix, not public/information_schema).",
                nameof(name));
        }

        return $"\"{name}\"";
    }

    private static string Qualified(string schema, string table) => $"{Identifier(schema)}.{Identifier(table)}";

    private static string EnableRowLevelSecurity(string schema, string table, string column, string? role = null)
    {
        var t = Qualified(schema, table);
        var c = Identifier(column);
        var to = role is null ? "" : $" TO {Identifier(role)}";
        return $"""
            ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {t} FORCE ROW LEVEL SECURITY;
            CREATE POLICY {Identifier(PolicyName)} ON {t}{to} USING ({c} = {CurrentWorkspaceExpression}) WITH CHECK ({c} = {CurrentWorkspaceExpression});
            """;
    }

    private static string TruncateIdentifier(string name) => name.Length <= 63 ? name : name[..63];

    // DocRelay objects never live in, or grant on, these schemas.
    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal) { "public", "information_schema" };

    [GeneratedRegex("^[a-z_][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifier();
}
