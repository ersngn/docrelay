using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.UnitTests.Tenancy;

public sealed class TenantSqlTests
{
    private const string Scope = "NULLIF(current_setting('app.workspace_id', true), '')::uuid";

    [Fact]
    public void Module_schema_is_private_and_usable_only_by_the_runtime_role()
    {
        var sql = TenantSql.CreateModuleSchema("contacts");

        Assert.Contains("CREATE SCHEMA IF NOT EXISTS \"contacts\";", sql, StringComparison.Ordinal);
        Assert.Contains("REVOKE ALL ON SCHEMA \"contacts\" FROM PUBLIC;", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT USAGE ON SCHEMA \"contacts\" TO \"docrelay_app\";", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE ON SCHEMA", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Tenant_table_gets_enabled_forced_policy_on_workspace_id()
    {
        var sql = TenantSql.EnableTenantRowLevelSecurity("contacts", "contacts");

        Assert.Contains("ALTER TABLE \"contacts\".\"contacts\" ENABLE ROW LEVEL SECURITY;", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE \"contacts\".\"contacts\" FORCE ROW LEVEL SECURITY;", sql, StringComparison.Ordinal);
        Assert.Contains(
            $"CREATE POLICY \"tenant_scope\" ON \"contacts\".\"contacts\" USING (\"workspace_id\" = {Scope}) WITH CHECK (\"workspace_id\" = {Scope});",
            sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Registry_table_policy_is_scoped_by_id()
    {
        var sql = TenantSql.EnableRegistryRowLevelSecurity("workspace", "workspaces");

        Assert.Contains($"USING (\"id\" = {Scope}) WITH CHECK (\"id\" = {Scope});", sql, StringComparison.Ordinal);
        Assert.Contains("FORCE ROW LEVEL SECURITY", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Runtime_grant_lists_only_requested_dml()
    {
        var sql = TenantSql.GrantRuntimeAccess("contacts", "contacts", RuntimePrivileges.Select | RuntimePrivileges.Insert);

        Assert.Equal("GRANT SELECT, INSERT ON TABLE \"contacts\".\"contacts\" TO \"docrelay_app\";", sql);
    }

    [Fact]
    public void Runtime_grant_requires_at_least_one_privilege()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TenantSql.GrantRuntimeAccess("contacts", "contacts", RuntimePrivileges.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Contacts")]                 // quoted identifiers are case-sensitive; lowercase only
    [InlineData("contacts; DROP TABLE x")]
    [InlineData("con\"tacts")]
    [InlineData("1contacts")]
    [InlineData("pg_catalog")]               // reserved system prefix
    [InlineData("public")]                   // never grant runtime access on the public schema
    [InlineData("information_schema")]
    [InlineData("a_very_long_identifier_that_exceeds_the_postgresql_limit_of_63_bytes")]
    public void Unsafe_identifiers_are_rejected(string identifier)
    {
        Assert.Throws<ArgumentException>(() => TenantSql.CreateModuleSchema(identifier));
        Assert.Throws<ArgumentException>(() => TenantSql.EnableTenantRowLevelSecurity("contacts", identifier));
    }
}
