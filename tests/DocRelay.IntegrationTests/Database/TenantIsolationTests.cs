using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Cross-tenant access is denied by PostgreSQL even when every application-level filter is bypassed
/// (AT-02 / AT-05 / API-02 database layer, Database Design DB-01).
/// </summary>
public sealed class TenantIsolationTests(PostgresFixture db) : IAsyncLifetime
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
        _parentsB = await SeedWorkspaceAsync(_services, _b, parents: 3);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Ef_filter_returns_only_scoped_rows()
    {
        var ids = await InScopeAsync(_services, _a, (context, ct) => context.Parents.Select(p => p.Id).ToListAsync(ct));

        Assert.Equal(_parentsA.Order(), ids.Order());
    }

    [Fact]
    public async Task Ignoring_query_filters_still_returns_only_scoped_rows()
    {
        var ids = await InScopeAsync(_services, _a, (context, ct) =>
            context.Parents.IgnoreQueryFilters().Select(p => p.Id).ToListAsync(ct));

        Assert.Equal(_parentsA.Order(), ids.Order());
    }

    [Fact]
    public async Task Raw_sql_with_explicit_other_tenant_predicate_returns_nothing()
    {
        var (fromSql, raw, registry) = await InScopeAsync(_services, _a, async (context, ct) =>
        {
            var viaEf = await context.Parents
                .FromSqlRaw("SELECT * FROM tenancy_probe.parents WHERE workspace_id = {0}", _b)
                .IgnoreQueryFilters()
                .CountAsync(ct);
            var viaAdo = await CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.parents WHERE workspace_id = $1", _b));
            var registryRows = await CountAsync(Raw(context, "SELECT count(*) FROM tenancy_probe.workspaces"));
            return (viaEf, viaAdo, registryRows);
        });

        Assert.Equal(0, fromSql);
        Assert.Equal(0L, raw);
        Assert.Equal(1L, registry); // only A's own registry row
    }

    [Fact]
    public async Task Other_tenant_rows_cannot_be_updated_or_deleted()
    {
        var (updated, deleted) = await InScopeAsync(_services, _a, async (context, _) =>
        {
            await using var update = Raw(context, "UPDATE tenancy_probe.parents SET name = 'hijacked' WHERE id = ANY($1)", _parentsB);
            await using var delete = Raw(context, "DELETE FROM tenancy_probe.parents WHERE id = ANY($1)", _parentsB);
            return (await update.ExecuteNonQueryAsync(Ct), await delete.ExecuteNonQueryAsync(Ct));
        });

        Assert.Equal(0, updated);
        Assert.Equal(0, deleted);
        var namesB = await InScopeAsync(_services, _b, (context, ct) => context.Parents.Select(p => p.Name).ToListAsync(ct));
        Assert.Equal(3, namesB.Count);
        Assert.DoesNotContain("hijacked", namesB);
    }

    [Fact]
    public async Task Raw_insert_into_other_tenant_is_rejected()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _a, async (context, _) =>
        {
            await using var insert = Raw(context,
                "INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ($1, $2, 'smuggled')", Guid.CreateVersion7(), _b);
            await insert.ExecuteNonQueryAsync(Ct);
        }));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Own_row_cannot_be_moved_to_another_tenant()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _a, async (context, _) =>
        {
            await using var move = Raw(context, "UPDATE tenancy_probe.parents SET workspace_id = $1 WHERE id = $2", _b, _parentsA[0]);
            await move.ExecuteNonQueryAsync(Ct);
        }));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Registry_row_of_another_workspace_cannot_be_created()
    {
        var error = await ThrowsPostgresAsync(() => InScopeAsync(_services, _a, async (context, _) =>
        {
            await using var insert = Raw(context, "INSERT INTO tenancy_probe.workspaces (id, name) VALUES ($1, 'foreign')", Guid.CreateVersion7());
            await insert.ExecuteNonQueryAsync(Ct);
        }));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Ef_write_guard_rejects_cross_tenant_create_before_sql_is_sent()
    {
        await ThrowsWithMessageAsync(() => InScopeAsync(_services, _a, (context, _) =>
        {
            context.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _b, Name = "smuggled" });
            return Task.CompletedTask;
        }), "must be created in the scoped workspace");
    }

    [Fact]
    public async Task Ef_write_guard_rejects_changing_workspace_id()
    {
        var childId = Guid.CreateVersion7();
        await InScopeAsync(_services, _a, (context, _) =>
        {
            context.Children.Add(new ProbeChild { Id = childId, WorkspaceId = _a, ParentId = _parentsA[0], Label = "own" });
            return Task.CompletedTask;
        });

        // WorkspaceId is only a foreign-key component here, so the tenant write guard is what stops it.
        await ThrowsWithMessageAsync(() => InScopeAsync(_services, _a, async (context, ct) =>
        {
            var child = await context.Children.FirstAsync(c => c.Id == childId, ct);
            child.WorkspaceId = _b;
        }), "WorkspaceId is immutable");
    }

    [Fact]
    public async Task Ef_rejects_changing_workspace_id_that_is_part_of_the_tenant_key()
    {
        await ThrowsWithMessageAsync(() => InScopeAsync(_services, _a, async (context, ct) =>
        {
            var parent = await context.Parents.FirstAsync(p => p.Id == _parentsA[1], ct);
            parent.WorkspaceId = _b;
        }), "is part of a key and so cannot be modified");
    }
}
