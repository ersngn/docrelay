using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W02 DB-1 (design W02.md §5.1, ADR-023 decision 4): the runtime role's new column UPDATE grants as behaviour, under the
/// unchanged RLS. Scoped to workspace A, an UPDATE of workspace B's rows touches nothing; without a scope nothing; a column
/// outside the grant is refused (42501) even in scope. Runs as the real <c>docrelay_app</c> login; transactions roll back.
/// </summary>
public sealed class WorkspaceSettingsDatabaseTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase _db = null!;
    private Guid _a;
    private Guid _b;

    public async ValueTask InitializeAsync()
    {
        _db = await IsolatedDatabase.CreateAsync(fixture, nameof(WorkspaceSettingsDatabaseTests));
        var owner = await WorkspaceFixtures.SeedUserAsync(_db, "w02-db");
        _a = await WorkspaceFixtures.SeedWorkspaceAsync(_db, owner);
        _b = await WorkspaceFixtures.SeedWorkspaceAsync(_db, owner);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_db);

    [Theory]
    [InlineData("UPDATE workspace.workspaces SET name = 'x', version = version + 1 WHERE id = $1")]
    [InlineData("UPDATE workspace.settings SET default_access_policy = 'email_otp', version = version + 1 WHERE workspace_id = $1")]
    public async Task DB_1_granted_updates_reach_only_the_scoped_workspace(string sql)
    {
        Assert.Equal(1L, await RoleSql.ExecAsync(_db.RuntimeConnectionString, sql, workspace: _a, rollback: true, values: _a));
        Assert.Equal(0L, await RoleSql.ExecAsync(_db.RuntimeConnectionString, sql, workspace: _a, rollback: true, values: _b));
        Assert.Equal(0L, await RoleSql.ExecAsync(_db.RuntimeConnectionString, sql, workspace: null, rollback: true, values: _a));
    }

    [Theory]
    [InlineData("UPDATE workspace.settings SET retention_days = 30 WHERE workspace_id = $1")]
    [InlineData("UPDATE workspace.settings SET link_ttl_hours = 24 WHERE workspace_id = $1")]
    [InlineData("UPDATE workspace.settings SET locale = 'en' WHERE workspace_id = $1")]
    [InlineData("UPDATE workspace.settings SET owner_mfa_required = true WHERE workspace_id = $1")]
    [InlineData("UPDATE workspace.settings SET workspace_id = workspace_id WHERE workspace_id = $1")]
    [InlineData("DELETE FROM workspace.settings WHERE workspace_id = $1")]
    [InlineData("UPDATE workspace.workspaces SET billing_country = 'US' WHERE id = $1")]
    [InlineData("UPDATE workspace.workspaces SET currency = 'USD' WHERE id = $1")]
    public async Task DB_1_columns_outside_the_grant_are_refused_even_in_scope(string sql) =>
        await RoleSql.AssertDeniedAsync(_db.RuntimeConnectionString, sql, workspace: _a, values: _a);

    [Fact]
    public async Task DB_1_the_reminder_column_accepts_only_null_or_a_uuidv7()
    {
        Assert.Equal(1L, await RoleSql.ExecAsync(_db.RuntimeConnectionString,
            "UPDATE workspace.settings SET default_reminder_policy_id = $2 WHERE workspace_id = $1", workspace: _a, rollback: true, values: [_a, Guid.CreateVersion7()]));
        foreach (var invalid in new[] { Guid.Empty, Guid.NewGuid() })
        {
            var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => RoleSql.ExecAsync(_db.RuntimeConnectionString,
                "UPDATE workspace.settings SET default_reminder_policy_id = $2 WHERE workspace_id = $1", workspace: _a, rollback: true, values: [_a, invalid]));
            Assert.Equal(("23514", "ck_settings_default_reminder_policy_id"), (error.SqlState, error.ConstraintName));
        }
    }
}
