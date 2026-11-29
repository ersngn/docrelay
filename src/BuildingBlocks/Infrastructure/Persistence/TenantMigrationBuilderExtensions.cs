using Microsoft.EntityFrameworkCore.Migrations;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Migration helpers that every module migration uses for tenant tables (ADR-013). EF conventions do
/// not create RLS, grants or registry policies; these must be explicit, reviewed migration SQL
/// (Database Design §06).
/// </summary>
public static class TenantMigrationBuilderExtensions
{
    public static MigrationBuilder CreateModuleSchema(this MigrationBuilder migrationBuilder, string schema)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(TenantSql.CreateModuleSchema(schema));
        return migrationBuilder;
    }

    public static MigrationBuilder RevokeModuleSchemaAccess(this MigrationBuilder migrationBuilder, string schema)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(TenantSql.RevokeModuleSchemaAccess(schema));
        return migrationBuilder;
    }

    /// <summary>ENABLE + FORCE RLS with the <c>tenant_scope</c> policy, then the runtime DML grant.</summary>
    public static MigrationBuilder AddTenantTableSecurity(
        this MigrationBuilder migrationBuilder, string schema, string table, RuntimePrivileges runtimePrivileges)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(TenantSql.EnableTenantRowLevelSecurity(schema, table));
        migrationBuilder.Sql(TenantSql.GrantRuntimeAccess(schema, table, runtimePrivileges));
        return migrationBuilder;
    }

    /// <summary>
    /// For <c>workspace.workspaces</c> (ADR-015 §1/§3): ENABLE + FORCE RLS, <c>tenant_scope</c> on <c>id</c>
    /// restricted to the runtime role, then the runtime grant.
    /// </summary>
    public static MigrationBuilder AddRuntimeOnlyRegistryTableSecurity(
        this MigrationBuilder migrationBuilder, string schema, string table, RuntimePrivileges runtimePrivileges)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(TenantSql.EnableRuntimeOnlyRegistryRowLevelSecurity(schema, table));
        migrationBuilder.Sql(TenantSql.GrantRuntimeAccess(schema, table, runtimePrivileges));
        return migrationBuilder;
    }

    /// <summary>Every tenant table: <c>workspace_id</c> references the product workspace registry.</summary>
    public static MigrationBuilder AddWorkspaceRegistryForeignKey(this MigrationBuilder migrationBuilder, string schema, string table)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(TenantSql.AddWorkspaceRegistryForeignKey(schema, table));
        return migrationBuilder;
    }

    /// <summary>For the workspace registry: the row whose id is the current workspace.</summary>
    public static MigrationBuilder AddRegistryTableSecurity(
        this MigrationBuilder migrationBuilder, string schema, string table, RuntimePrivileges runtimePrivileges)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(TenantSql.EnableRegistryRowLevelSecurity(schema, table));
        migrationBuilder.Sql(TenantSql.GrantRuntimeAccess(schema, table, runtimePrivileges));
        return migrationBuilder;
    }
}
