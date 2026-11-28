using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Endpoints.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// The F03 pipeline on real PostgreSQL with RLS (ADR-014, ADR-013 decision 3): the authorizer verifies a
/// (synthetic) membership, the pipeline enters the scope, the handler reads in a scoped tenant
/// transaction with keyset paging, and cursors stay bound to the workspace and filters.
/// </summary>
public sealed class PipelineTenantQueryTests(PostgresFixture db) : IAsyncLifetime
{
    private readonly Guid _workspaceA = Guid.CreateVersion7();
    private readonly Guid _workspaceB = Guid.CreateVersion7();
    private readonly Guid _workspaceC = Guid.CreateVersion7();
    private ServiceProvider _services = null!;

    public sealed record ListParents(Guid WorkspaceSelector, string? NameFilter, PageRequest Page) : IQuery<Page<Guid>>;

    public sealed class Members
    {
        public Dictionary<string, Guid[]> Of { get; } = new(StringComparer.Ordinal);
    }

    public sealed class ListParentsAuthorizer(Members members) : IRequestAuthorizer<ListParents>
    {
        public Task<AuthorizationDecision> AuthorizeAsync(ListParents request, ICurrentActor actor, CancellationToken cancellationToken) =>
            Task.FromResult(members.Of.TryGetValue(actor.SubjectId!, out var ws) && ws.Contains(request.WorkspaceSelector)
                ? AuthorizationDecision.AllowWorkspace(request.WorkspaceSelector)
                : AuthorizationDecision.Deny(Error.NotFound));
    }

    internal sealed class ListParentsHandler(ProbeDbContext context, IWorkspaceScope scope, ICurrentActor actor, ICursorProtector cursors)
        : IQueryHandler<ListParents, Page<Guid>>
    {
        public Task<Result<Page<Guid>>> HandleAsync(ListParents query, CancellationToken cancellationToken) =>
            context.ExecuteInTenantTransactionAsync<Result<Page<Guid>>>(async ct =>
            {
                var binding = CursorBinding.ForCurrent(scope, actor, "probe.parents", FilterDigest.Compute([new("name", query.NameFilter)]), "id:asc");
                var start = CursorPaging.Start(cursors, query.Page, binding);
                if (!start.IsSuccess)
                {
                    return start.Error;
                }

                // Deliberately no workspace predicate: the EF filter and RLS confine rows to the entered scope.
                var rows = context.Parents.IgnoreQueryFilters().AsQueryable();
                if (query.NameFilter is not null)
                {
                    rows = rows.Where(p => p.Name == query.NameFilter);
                }

                if (start.Value is { } after)
                {
                    rows = rows.Where(p => p.Id.CompareTo(after.Id) > 0);
                }

                var ids = await rows.OrderBy(p => p.Id).Select(p => p.Id).Take(query.Page.Limit + 1).ToListAsync(ct);
                return CursorPaging.ToPage(ids, query.Page.Limit, id => new KeysetPosition(DateTimeOffset.UnixEpoch, id), cursors, binding);
            }, cancellationToken);
    }

    /// <summary>Per-scope synthetic caller, standing in for the authenticated session of I02.</summary>
    public sealed class SettableActor : ICurrentActor
    {
        public string? Subject { get; set; }

        public bool IsAuthenticated => Subject is not null;

        public ActorAudience Audience => ActorAudience.Business;

        public string? SubjectId => Subject;
    }

    public async ValueTask InitializeAsync()
    {
        var protector = new DataProtectionCursorProtector(new EphemeralDataProtectionProvider());
        _services = db.CreateRuntimeServices(services: s =>
        {
            s.AddScoped<SettableActor>();
            s.AddScoped<ICurrentActor>(sp => sp.GetRequiredService<SettableActor>());
            s.AddDocRelayCqrs();
            s.AddSingleton<ICursorProtector>(protector);
            s.AddSingleton(new Members { Of = { ["member-ab"] = [_workspaceA, _workspaceB], ["member-a"] = [_workspaceA] } });
            s.AddQueryHandler<ListParents, Page<Guid>, ListParentsHandler>();
            s.AddRequestAuthorizer<ListParents, ListParentsAuthorizer>();
        });

        await SeedWorkspaceAsync(_services, _workspaceA, parents: 5);
        await SeedWorkspaceAsync(_services, _workspaceB, parents: 3);
        await SeedWorkspaceAsync(_services, _workspaceC, parents: 2);
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    private async Task<(Result<Page<Guid>> Result, Guid? EnteredWorkspace)> Query(string subject, Guid selector, string? cursor, int limit = 2, string? name = null)
    {
        await using var scope = _services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SettableActor>().Subject = subject;
        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().QueryAsync(new ListParents(selector, name, new PageRequest(limit, cursor)), Ct);
        return (result, scope.ServiceProvider.GetRequiredService<IWorkspaceScope>().WorkspaceId);
    }

    [Fact]
    public async Task Member_pages_through_only_the_authorized_workspace()
    {
        var all = new List<Guid>();
        string? cursor = null;
        do
        {
            var (result, entered) = await Query("member-ab", _workspaceA, cursor);
            Assert.Equal(_workspaceA, entered);
            all.AddRange(result.Value.Items);
            cursor = result.Value.NextCursor;
        }
        while (cursor is not null);

        var expected = await InScopeAsync(_services, _workspaceA, (ctx, ct) => ctx.Parents.OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(ct));
        Assert.Equal(expected, all);
        Assert.Equal(5, all.Count);
    }

    [Fact]
    public async Task Non_member_selector_is_not_found_and_no_scope_is_entered()
    {
        var (result, entered) = await Query("member-a", _workspaceC, cursor: null);

        Assert.Equal(ErrorCodes.NotFound, result.Error.Code);
        Assert.Null(entered);
    }

    [Fact]
    public async Task Cursor_from_one_workspace_is_rejected_in_another_the_caller_may_read()
    {
        var (first, _) = await Query("member-ab", _workspaceA, cursor: null);

        var (substituted, _) = await Query("member-ab", _workspaceB, first.Value.NextCursor);

        Assert.Equal(ErrorCodes.InvalidCursor, substituted.Error.Code);
    }

    [Fact]
    public async Task Cursor_is_bound_to_the_filter_and_the_actor()
    {
        var (first, _) = await Query("member-ab", _workspaceA, cursor: null);

        var (otherFilter, _) = await Query("member-ab", _workspaceA, first.Value.NextCursor, name: "synthetic parent");
        var (otherActor, _) = await Query("member-a", _workspaceA, first.Value.NextCursor);

        Assert.Equal(ErrorCodes.InvalidCursor, otherFilter.Error.Code);
        Assert.Equal(ErrorCodes.InvalidCursor, otherActor.Error.Code);
    }
}
