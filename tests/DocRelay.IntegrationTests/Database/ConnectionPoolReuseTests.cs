using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// F02 criterion 3: when a pooled physical connection is reused, workspace A's data and setting are never
/// visible to B or to an unscoped user. The pool is limited to ONE connection so every step provably runs
/// on the same PostgreSQL backend (asserted via pg_backend_pid).
/// </summary>
public sealed class ConnectionPoolReuseTests(PostgresFixture db) : IAsyncLifetime
{
    private ServiceProvider _services = null!;
    private readonly Guid _a = Guid.CreateVersion7();
    private readonly Guid _b = Guid.CreateVersion7();
    private Guid[] _parentsA = [];
    private Guid[] _parentsB = [];

    public async ValueTask InitializeAsync()
    {
        _services = db.CreateRuntimeServices(csb =>
        {
            csb.MaxPoolSize = 1;
            csb.MinPoolSize = 0;
        });
        _parentsA = await SeedWorkspaceAsync(_services, _a, parents: 2);
        _parentsB = await SeedWorkspaceAsync(_services, _b, parents: 1);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Same_physical_connection_switches_A_then_B_then_none_without_leakage()
    {
        var (pidA, idsA) = await ReadAsync(_a);
        var (pidB, idsB) = await ReadAsync(_b);
        var (pidNone, setting, visible) = await ReadUnscopedAsync();

        Assert.Equal(pidA, pidB);
        Assert.Equal(pidA, pidNone);
        Assert.Equal(_parentsA.Order(), idsA.Order());
        Assert.Equal(_parentsB.Order(), idsB.Order());
        Assert.True(string.IsNullOrEmpty(setting), $"setting leaked: '{setting}'");
        Assert.Equal(0L, visible);
    }

    [Fact]
    public async Task Rolled_back_transaction_leaves_no_setting_on_the_connection()
    {
        var (pidA, _) = await ReadAsync(_a);
        await Assert.ThrowsAsync<InvalidOperationException>(() => InScopeAsync(_services, _a, async (context, ct) =>
        {
            _ = await context.Parents.CountAsync(ct);
            throw new InvalidOperationException("simulated failure mid-transaction");
        }));

        var (pidNone, setting, visible) = await ReadUnscopedAsync();
        var (_, idsB) = await ReadAsync(_b);

        Assert.Equal(pidA, pidNone);
        Assert.True(string.IsNullOrEmpty(setting), $"setting leaked after rollback: '{setting}'");
        Assert.Equal(0L, visible);
        Assert.Equal(_parentsB.Order(), idsB.Order());
    }

    /// <summary>
    /// No pool return happens here, so Npgsql's reset cannot hide a non-local set_config. Since P1-D the tenant executor
    /// owns its connection (a context can no longer run the standalone transaction on a connection it holds open), so the
    /// held-open connection is adopted the F02 way: the interceptor applies the scope on adoption, with the same code as for
    /// the executor's transactions, and after COMMIT the very same physical connection carries no scope.
    /// </summary>
    [Fact]
    public async Task Interceptor_setting_is_transaction_local_on_a_connection_held_open()
    {
        var source = _services.GetRequiredService<RuntimeDataSource>().DataSource;
        await using var connection = await source.OpenConnectionAsync(Ct);
        long inside;
        await using (var scope = _services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Tenancy.WorkspaceScope>().Enter(_a);
            var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            context.Database.SetDbConnection(connection, contextOwnsConnection: false);
            await context.Database.UseTransactionAsync(transaction, Ct);
            inside = await context.Parents.IgnoreQueryFilters().LongCountAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        await using var after = new NpgsqlCommand(
            "SELECT coalesce(current_setting('app.workspace_id', true), ''), (SELECT count(*) FROM tenancy_probe.parents)", connection);
        await using var reader = await after.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);

        Assert.Equal(_parentsA.Length, inside);
        Assert.Equal("", reader.GetString(0));
        Assert.Equal(0L, reader.GetInt64(1));
    }

    /// <summary>P1-D: a context holding an open connection of its own cannot join a tenant transaction (its connection
    /// would stay open behind the executor's); the transaction fails closed.</summary>
    [Fact]
    public async Task A_context_holding_its_own_open_connection_cannot_join_a_tenant_transaction()
    {
        await using var scope = _services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<DocRelay.BuildingBlocks.Application.Tenancy.WorkspaceScope>().Enter(_a);
        var context = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        await context.Database.OpenConnectionAsync(Ct);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.ExecuteInTenantTransactionAsync(
                _ => CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.parents")), Ct));
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    [Fact]
    public async Task Session_level_setting_does_not_survive_return_to_the_pool()
    {
        var source = _services.GetRequiredService<RuntimeDataSource>().DataSource;
        int pidBug;
        await using (var buggy = await source.OpenConnectionAsync(Ct))
        {
            // Simulates a code defect that sets the workspace for the whole session (is_local = false).
            await using var set = new NpgsqlCommand("SELECT set_config('app.workspace_id', $1, false), pg_backend_pid()", buggy);
            set.Parameters.Add(new NpgsqlParameter { Value = _a.ToString("D") });
            await using var reader = await set.ExecuteReaderAsync(Ct);
            await reader.ReadAsync(Ct);
            pidBug = reader.GetInt32(1);
        }

        var (pidNext, setting, visible) = await ReadUnscopedAsync();

        Assert.Equal(pidBug, pidNext);
        Assert.True(string.IsNullOrEmpty(setting), $"session setting survived pool return: '{setting}'");
        Assert.Equal(0L, visible);
    }

    [Fact]
    public async Task Concurrent_tenants_on_a_shared_pool_never_see_each_other()
    {
        await using var shared = db.CreateRuntimeServices(csb => csb.MaxPoolSize = 4);
        var expected = new Dictionary<Guid, Guid[]> { [_a] = _parentsA, [_b] = _parentsB };

        var runs = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? _a : _b).Select(async workspace =>
        {
            var ids = await InScopeAsync(shared, workspace, (context, ct) =>
                context.Parents.IgnoreQueryFilters().Select(p => p.Id).ToListAsync(ct));
            return (workspace, ids);
        });

        foreach (var (workspace, ids) in await Task.WhenAll(runs))
        {
            Assert.Equal(expected[workspace].Order(), ids.Order());
        }
    }

    private Task<(int Pid, List<Guid> Ids)> ReadAsync(Guid workspace) =>
        InScopeAsync(_services, workspace, async (context, ct) =>
        {
            var pid = (int)await CountAsync(Raw(context, "SELECT pg_backend_pid()"));
            var ids = await context.Parents.IgnoreQueryFilters().Select(p => p.Id).ToListAsync(ct);
            return (pid, ids);
        });

    private async Task<(int Pid, string? Setting, long Visible)> ReadUnscopedAsync()
    {
        var source = _services.GetRequiredService<RuntimeDataSource>().DataSource;
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT pg_backend_pid(), current_setting('app.workspace_id', true), (SELECT count(*) FROM tenancy_probe.parents)", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(2));
    }
}
