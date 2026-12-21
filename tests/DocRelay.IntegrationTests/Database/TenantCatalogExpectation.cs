namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The reviewed tenant-isolation facts every schema must satisfy (ADR-013, ADR-015 §1, §3 and §9), owned by the tests
/// and independent of the code under test: nothing here is read from production code or rendered by it (P1-B). The
/// two policy expressions are PostgreSQL's own deparse, captured once from PostgreSQL 17 after migrating main
/// <c>cec159e</c> and compared with the deparse of the SQL helpers that existed at that commit (identical).
/// </summary>
internal static class TenantCatalogExpectation
{
    public const string PolicyName = "tenant_scope";

    /// <summary>The transaction-local setting that carries the verified workspace.</summary>
    public const string WorkspaceSetting = "app.workspace_id";

    public const string RegistrySchema = "workspace";

    public const string RegistryTable = "workspaces";

    /// <summary>USING and WITH CHECK of the policy on a tenant table (a row of the current workspace).</summary>
    public const string TenantPolicy = "(workspace_id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)";

    /// <summary>USING and WITH CHECK of the policy on a registry table (the row that is the current workspace).</summary>
    public const string RegistryPolicy = "(id = (NULLIF(current_setting('app.workspace_id'::text, true), ''::text))::uuid)";

    /// <summary>
    /// Shared tables whose policy is restricted to the runtime role (ADR-015 §3, §9). U01 (ADR-015 A12.1, ADR-016 Amendment A1):
    /// the three catch-up messaging tables, which the scheduler reads through its own narrowed policies.
    /// </summary>
    public static IReadOnlySet<string> RuntimeOnlyPolicyTables { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "workspace.workspaces", "workspace.memberships",
        "messaging.outbox_messages", "messaging.inbox_messages", "messaging.jobs",
    };

    /// <summary>Every application schema: its owner (<c>schema|owner|role</c>) and each privilege of another role (<c>schema|role|privilege</c>). PUBLIC holds none.</summary>
    public static IReadOnlySet<string> SchemaAccess { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "access|owner|docrelay_migrator",
        "access|docrelay_app|USAGE",
        "audit|owner|docrelay_migrator",
        "audit|docrelay_app|USAGE",
        "automation|owner|docrelay_migrator",
        "automation|docrelay_app|USAGE",
        "billing|owner|docrelay_migrator",
        "billing|docrelay_app|USAGE",
        "collections|owner|docrelay_migrator",
        "collections|docrelay_app|USAGE",
        "contacts|owner|docrelay_migrator",
        "contacts|docrelay_app|USAGE",
        "documents|owner|docrelay_migrator",
        "documents|docrelay_app|USAGE",
        "exports|owner|docrelay_migrator",
        "exports|docrelay_app|USAGE",
        "identity|owner|docrelay_migrator",
        "identity|docrelay_control|USAGE",
        "identity|docrelay_mailer|USAGE",
        "messaging|owner|docrelay_migrator",
        "messaging|docrelay_app|USAGE",
        "messaging|docrelay_scheduler|USAGE",
        "reporting|owner|docrelay_migrator",
        "reporting|docrelay_app|USAGE",
        "templates|owner|docrelay_migrator",
        "templates|docrelay_app|USAGE",
        "workspace|owner|docrelay_migrator",
        "workspace|docrelay_app|USAGE",
        "workspace|docrelay_control|USAGE", // W01 (ADR-015 A9): the directory and the reservations; table access is column-exact
    };

    /// <summary>The product roles and their attributes; none is a superuser, bypasses RLS, is a member of another role or carries a role-level setting.</summary>
    public static IReadOnlySet<string> Roles { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "docrelay_app|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=false|config=|memberof=",
        "docrelay_control|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=false|config=|memberof=",
        "docrelay_mailer|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=false|config=|memberof=",
        "docrelay_migrator|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=true|config=|memberof=",
        "docrelay_scheduler|super=false|bypassrls=false|createrole=false|createdb=false|login=true|inherit=false|config=|memberof=",
    };

    /// <summary>The DDL of the canonical tenant policy, as a test writes it (never rendered by a production helper).</summary>
    public static string TenantPolicyDdl(string schema, string table) => $"""
        ALTER TABLE {schema}.{table} ENABLE ROW LEVEL SECURITY;
        ALTER TABLE {schema}.{table} FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON {schema}.{table}
          USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid)
          WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
        """;

    /// <summary>The DDL of the canonical registry policy (a table whose <c>id</c> is the workspace).</summary>
    public static string RegistryPolicyDdl(string schema, string table) => $"""
        ALTER TABLE {schema}.{table} ENABLE ROW LEVEL SECURITY;
        ALTER TABLE {schema}.{table} FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON {schema}.{table}
          USING (id = NULLIF(current_setting('app.workspace_id', true), '')::uuid)
          WITH CHECK (id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
        """;

    /// <summary>The DDL of the product-registry foreign key of a tenant table.</summary>
    public static string RegistryForeignKeyDdl(string schema, string table) =>
        $"ALTER TABLE {schema}.{table} ADD CONSTRAINT fk_{table}_workspace FOREIGN KEY (workspace_id) REFERENCES workspace.workspaces (id) ON DELETE RESTRICT;";
}
