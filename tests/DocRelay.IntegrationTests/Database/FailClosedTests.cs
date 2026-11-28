using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>F02 criterion 2: without tenant context every query fails closed.</summary>
public sealed class FailClosedTests(PostgresFixture db) : IAsyncLifetime
{
    private ServiceProvider _services = null!;
    private readonly Guid _workspace = Guid.CreateVersion7();

    public async ValueTask InitializeAsync()
    {
        _services = db.CreateRuntimeServices();
        await SeedWorkspaceAsync(_services, _workspace);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Raw_sql_without_setting_sees_no_rows_even_though_rows_exist()
    {
        var source = _services.GetRequiredService<RuntimeDataSource>().DataSource;
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);

        foreach (var table in new[] { "workspaces", "parents", "children" })
        {
#pragma warning disable CA2100 // constant table names
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM tenancy_probe.{table}", connection, transaction);
#pragma warning restore CA2100
            Assert.Equal(0L, await CountAsync(count));
        }

        Assert.Equal(2L, await CountInScopeAsync(_workspace));
    }

    [Fact]
    public async Task Raw_insert_without_setting_is_rejected_by_rls()
    {
        var source = _services.GetRequiredService<RuntimeDataSource>().DataSource;
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ($1, $2, 'x')", connection);
        insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        insert.Parameters.Add(new NpgsqlParameter { Value = _workspace });

        var error = await ThrowsPostgresAsync(() => insert.ExecuteNonQueryAsync(Ct));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Ef_query_without_entered_scope_throws_before_reaching_the_database()
    {
        await using var scope = _services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        // Implicit query: no scoped transaction exists, so the command guard stops it.
        await ThrowsWithMessageAsync(() => context.Parents.IgnoreQueryFilters().ToListAsync(Ct), "workspace-scoped transaction");
        // Explicit transaction: refused before BEGIN because there is no verified scope.
        await ThrowsWithMessageAsync(() => context.Database.BeginTransactionAsync(Ct), "verified workspace scope");
        await ThrowsWithMessageAsync(
            () => context.ExecuteInTenantTransactionAsync(ct => context.Parents.ToListAsync(ct), Ct), "verified workspace scope");
        Assert.Null(context.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Ef_query_outside_a_scoped_transaction_throws_even_with_scope()
    {
        await using var scope = _services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_workspace);
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await ThrowsWithMessageAsync(() => context.Parents.ToListAsync(Ct), "workspace-scoped transaction");
        await ThrowsWithMessageAsync(
            () => context.Database.ExecuteSqlRawAsync("SELECT 1", Ct), "workspace-scoped transaction");
    }

    [Fact]
    public async Task Nested_tenant_transactions_are_rejected()
    {
        await ThrowsWithMessageAsync(
            () => InScopeAsync(_services, _workspace, (context, ct) => context.ExecuteInTenantTransactionAsync(_ => Task.CompletedTask, ct)),
            "must not be nested");
    }

    [Fact]
    public async Task Malformed_setting_value_errors_instead_of_matching_rows()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _workspace, async (context, _) =>
        {
            await using (var set = Raw(context, "SELECT set_config('app.workspace_id', 'not-a-uuid', true)"))
            {
                await set.ExecuteNonQueryAsync(Ct);
            }

            await CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.parents"));
        }));

        Assert.Equal(PostgresErrorCodes.InvalidTextRepresentation, error.SqlState);
    }

    [Fact]
    public async Task Runtime_role_cannot_switch_row_security_off()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _workspace, async (context, _) =>
        {
            await using (var off = Raw(context, "SET LOCAL row_security = off"))
            {
                await off.ExecuteNonQueryAsync(Ct);
            }

            await CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.parents"));
        }));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    private Task<long> CountInScopeAsync(Guid workspace) =>
        InScopeAsync(_services, workspace, (context, _) => CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.parents")));
}
