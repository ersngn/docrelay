using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// F02-T03 / Database Design DB-02: a child row can only reference a parent of the same workspace, via
/// the composite key (workspace_id, parent_id) → parents(workspace_id, id). This is structural: it holds
/// for the runtime role, the owner and even a superuser that bypasses RLS.
/// </summary>
public sealed class CompositeForeignKeyTests(PostgresFixture db) : IAsyncLifetime
{
    private const string InsertChild =
        "INSERT INTO tenancy_probe.children (id, workspace_id, parent_id, label) VALUES ($1, $2, $3, 'child')";

    private ServiceProvider _services = null!;
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();
    private Guid[] _parentsA = [];
    private Guid[] _parentsB = [];

    public async ValueTask InitializeAsync()
    {
        _services = db.CreateRuntimeServices();
        _parentsA = await SeedWorkspaceAsync(_services, _a, parents: 1);
        _parentsB = await SeedWorkspaceAsync(_services, _b, parents: 1);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Same_workspace_child_is_accepted()
    {
        await InScopeAsync(_services, _a, (context, _) =>
        {
            context.Children.Add(new ProbeChild { Id = Guid.CreateVersion7(), WorkspaceId = _a, ParentId = _parentsA[0], Label = "ok" });
            return Task.CompletedTask;
        });

        var count = await InScopeAsync(_services, _a, (context, _) =>
            CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", _parentsA[0])));
        Assert.Equal(1L, count);
    }

    [Fact]
    public async Task Runtime_role_cannot_attach_child_to_other_tenant_parent()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _a, async (context, _) =>
        {
            await using var insert = Raw(context, InsertChild, Guid.CreateVersion7(), _a, _parentsB[0]);
            await insert.ExecuteNonQueryAsync(Ct);
        }));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }

    [Fact]
    public async Task Ef_cannot_attach_child_to_other_tenant_parent()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _a, (context, _) =>
        {
            context.Children.Add(new ProbeChild { Id = Guid.CreateVersion7(), WorkspaceId = _a, ParentId = _parentsB[0], Label = "x" });
            return Task.CompletedTask;
        }));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }

    [Fact]
    public async Task Superuser_bypassing_rls_still_cannot_create_cross_tenant_reference()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var insert = new NpgsqlCommand(InsertChild, connection);
        insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        insert.Parameters.Add(new NpgsqlParameter { Value = _a });
        insert.Parameters.Add(new NpgsqlParameter { Value = _parentsB[0] });

        var error = await ThrowsPostgresAsync(() => insert.ExecuteNonQueryAsync(Ct));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }

    [Fact]
    public async Task Tenant_row_cannot_reference_an_unregistered_workspace()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ($1, $2, 'orphan')", connection);
        insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });

        var error = await ThrowsPostgresAsync(() => insert.ExecuteNonQueryAsync(Ct));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
    }
}
