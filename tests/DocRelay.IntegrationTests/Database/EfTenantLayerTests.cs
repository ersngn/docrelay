using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The EF layers on their own (filter, write guard, every interceptor path), independent of RLS results.
/// </summary>
public sealed class EfTenantLayerTests(PostgresFixture db) : IAsyncLifetime
{
    private ServiceProvider _services = null!;
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();
    private Guid[] _parentsA = [];
    private Guid[] _parentsB = [];

    public async ValueTask InitializeAsync()
    {
        _services = db.CreateRuntimeServices();
        _parentsA = await SeedWorkspaceAsync(_services, _a, parents: 2);
        _parentsB = await SeedWorkspaceAsync(_services, _b, parents: 1);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Every_tenant_root_entity_carries_the_named_tenant_filter_next_to_module_filters()
    {
        await using var scope = _services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        foreach (var type in context.Model.GetEntityTypes().Where(t => typeof(ITenantRow).IsAssignableFrom(t.ClrType)))
        {
            var names = type.GetDeclaredQueryFilters().Select(f => f.Key).ToList();
            Assert.Contains(TenantDbContext.TenantFilterName, names);
        }

        var children = context.Model.FindEntityType(typeof(ProbeChild))!.GetDeclaredQueryFilters().Select(f => f.Key);
        Assert.Contains(ProbeDbContext.HiddenFilterName, children);

        var where = WhereClause(context.Children.ToQueryString());
        Assert.Contains("workspace_id", where, StringComparison.Ordinal);
        Assert.Contains("'hidden'", where, StringComparison.Ordinal);
    }

    private static string WhereClause(string sql)
    {
        var index = sql.IndexOf("WHERE", StringComparison.Ordinal);
        Assert.True(index >= 0, $"no WHERE clause in: {sql}");
        return sql[index..];
    }

    [Fact]
    public async Task Ignoring_only_the_module_filter_keeps_the_tenant_filter()
    {
        await using var scope = _services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var where = WhereClause(context.Children.IgnoreQueryFilters([ProbeDbContext.HiddenFilterName]).ToQueryString());

        Assert.Contains("workspace_id", where, StringComparison.Ordinal);
        Assert.DoesNotContain("'hidden'", where, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Synchronous_paths_are_scoped_and_isolated()
    {
        await using var scope = _services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_a);
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        using (var transaction = context.Database.BeginTransaction())
        {
            var ids = context.Parents.IgnoreQueryFilters().Select(p => p.Id).ToList();
            Assert.Equal(_parentsA.Order(), ids.Order());

            context.Children.Add(new ProbeChild { Id = Guid.CreateVersion7(), WorkspaceId = _a, ParentId = _parentsA[0], Label = "sync" });
            Assert.Equal(1, context.SaveChanges());
            transaction.Commit();
        }

        Assert.Throws<InvalidOperationException>(() => context.Parents.ToList());
    }

    [Fact]
    public async Task Adopted_external_transaction_is_scoped_before_use()
    {
        var source = _services.GetRequiredService<RuntimeDataSource>().DataSource;
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);

        await using var scope = _services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_a);
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        context.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await context.Database.UseTransactionAsync(transaction, Ct);

        var ids = await context.Parents.IgnoreQueryFilters().Select(p => p.Id).ToListAsync(Ct);
        await using var setting = new NpgsqlCommand("SELECT current_setting('app.workspace_id', true)", connection, transaction);

        Assert.Equal(_parentsA.Order(), ids.Order());
        Assert.Equal(_a.ToString("D"), (string?)await setting.ExecuteScalarAsync(Ct));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task Single_insert_save_outside_the_helper_still_runs_in_a_scoped_transaction()
    {
        var id = Guid.CreateVersion7();
        await using (var scope = _services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_a);
            var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
            context.Children.Add(new ProbeChild { Id = id, WorkspaceId = _a, ParentId = _parentsA[1], Label = "implicit" });
            Assert.Equal(1, await context.SaveChangesAsync(Ct));
        }

        var foundInA = await InScopeAsync(_services, _a, (context, ct) => context.Children.AnyAsync(c => c.Id == id, ct));
        var foundInB = await InScopeAsync(_services, _b, (context, ct) => context.Children.IgnoreQueryFilters().AnyAsync(c => c.Id == id, ct));
        Assert.True(foundInA);
        Assert.False(foundInB);
    }

    [Fact]
    public async Task Bulk_update_and_delete_cannot_reach_other_tenants()
    {
        var (updated, deleted) = await InScopeAsync(_services, _a, async (context, ct) =>
        {
            var u = await context.Parents.IgnoreQueryFilters().Where(p => p.WorkspaceId == _b)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "bulk-hijack"), ct);
            var d = await context.Parents.IgnoreQueryFilters().Where(p => p.WorkspaceId == _b).ExecuteDeleteAsync(ct);
            return (u, d);
        });

        Assert.Equal(0, updated);
        Assert.Equal(0, deleted);
        var namesB = await InScopeAsync(_services, _b, (context, ct) => context.Parents.Select(p => p.Name).ToListAsync(ct));
        Assert.Equal(["synthetic parent"], namesB);
    }

    [Fact]
    public async Task Bulk_update_cannot_move_rows_to_another_tenant()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _a, (context, ct) =>
            context.Parents.Where(p => p.Id == _parentsA[0]).ExecuteUpdateAsync(s => s.SetProperty(p => p.WorkspaceId, _b), ct)));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public async Task Write_guard_rejects_attached_rows_of_another_tenant(EntityState state)
    {
        await ThrowsWithMessageAsync(() => InScopeAsync(_services, _a, (context, _) =>
        {
            var foreign = new ProbeParent { Id = _parentsB[0], WorkspaceId = _b, Name = "forged" };
            context.Attach(foreign).State = state;
            return Task.CompletedTask;
        }), "belongs to another workspace");
    }
}
