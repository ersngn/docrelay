using System.Data.Common;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D targeted review §2: overlapping use of one tenant transaction, on real PostgreSQL. Child tasks created inside the
/// owner's work inherit its async flow, so flow ownership alone does not make execution exclusive. The executor
/// therefore lets joined operations run one at a time and rejects (fails closed, disqualifying the transaction) any
/// overlapping one; parallel database operations are not supported. Every case is synchronized with task completion
/// sources, never with timing.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantTransactionConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly EnlistmentHook _hook = new();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantTransactionConcurrencyTests));
        _h = MessagingHarness.Create(db, configureApi: s => s.ConfigureDbContext<ProbeDbContext>(o => o.AddInterceptors(_hook)));
        await _h.SeedWorkspaceAsync(_wa);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private AsyncServiceScope Scope()
    {
        var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        return scope;
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task WriteAsync(ProbeDbContext probe, string name, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    /// <summary>Runs an action inside the probe's adoption of the transaction (its enlistment is still incomplete).</summary>
    private sealed class EnlistmentHook : DbTransactionInterceptor
    {
        public Func<ProbeDbContext, Task>? DuringAdoption { get; set; }

        public override async ValueTask<DbTransaction> TransactionUsedAsync(
            DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (DuringAdoption is { } action && eventData.Context is ProbeDbContext probe)
            {
                DuringAdoption = null;
                await action(probe);
            }

            return result;
        }
    }

    // ---------- legitimate use stays supported ----------

    [Fact]
    public async Task Sequential_and_nested_joins_remain_supported()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, "sequential-1", ct);
            await WriteAsync(probe, "sequential-2", ct);
            // A join inside a join's work (the job-completion pattern: a consumer effect inside CompleteJob).
            await messaging.ExecuteInTenantTransactionAsync(async c =>
            {
                await WriteAsync(probe, "nested", c);
                await WriteAsync(probe, "nested-again", c); // sequential inside the nesting level too
            }, ct);
            return TransactionOutcome.Commit(0);
        }, Ct);

        Assert.Equal(1L, await Parents("sequential-1"));
        Assert.Equal(1L, await Parents("sequential-2"));
        Assert.Equal(1L, await Parents("nested"));
        Assert.Equal(1L, await Parents("nested-again"));
    }

    // ---------- A, B, E: child tasks of the owner overlapping ----------

    [Theory]
    [InlineData(true)] // A: both children join the same context
    [InlineData(false)] // B: different contexts on the same physical connection
    public async Task An_overlapping_child_join_is_rejected_and_even_when_swallowed_nothing_commits(bool sameContext)
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var entered = Gate();
        var release = Gate();
        Exception? rejected = null;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            // Both children inherit the owner's flow (and therefore its ownership).
            var first = Task.Run(() => probe.ExecuteInTenantTransactionAsync(async c =>
            {
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "overlap-first" });
                await probe.SaveChangesAsync(c);
                entered.SetResult();
                await release.Task;
            }, ct), ct);
            await entered.Task;
            var second = Task.Run(() => sameContext
                ? WriteAsync(probe, "overlap-second", ct)
                : messaging.ExecuteInTenantTransactionAsync(c => messaging.Jobs.CountAsync(c), ct), ct);
            rejected = await Record.ExceptionAsync(() => second); // E: the owner swallows the rejection …
            release.SetResult();
            await first;
            return TransactionOutcome.Commit(0); // … and asks for a commit
        }, Ct));

        Assert.IsType<InvalidOperationException>(rejected);
        Assert.Contains("never overlap", rejected!.Message, StringComparison.Ordinal);
        Assert.Contains("aborted", error.Message, StringComparison.Ordinal); // refused: the rejection disqualified it
        Assert.Equal(0L, await Parents("overlap-first"));
        Assert.Equal(0L, await Parents("overlap-second"));
    }

    [Fact]
    public async Task Overlapping_children_inside_a_joined_operation_are_rejected_too()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var entered = Gate();
        var release = Gate();
        Exception? rejected = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(async c =>
            {
                var first = Task.Run(() => probe.ExecuteInTenantTransactionAsync(async c2 =>
                {
                    entered.SetResult();
                    await release.Task;
                }, c), c);
                await entered.Task;
                rejected = await Record.ExceptionAsync(() => Task.Run(() => WriteAsync(probe, "nested-overlap", c), c));
                release.SetResult();
                await first;
            }, ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Contains("never overlap", Assert.IsType<InvalidOperationException>(rejected).Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("nested-overlap"));
    }

    /// <summary>
    /// A child task started inside a joined operation that outlives it still carries that finished operation. It must not
    /// take the finished operation's (free) child lease and run beside the owner's next top-level join.
    /// </summary>
    [Fact]
    public async Task A_child_that_outlives_its_joined_operation_cannot_overlap_the_next_one()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var secondRunning = Gate();
        var childDone = Gate();
        Task<Exception?>? child = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(c =>
            {
                child = Task.Run(async () =>
                {
                    await secondRunning.Task; // the first operation has finished; the next one is running
                    var error = await Record.ExceptionAsync(() => WriteAsync(probe, "outliving-child", CancellationToken.None));
                    childDone.SetResult();
                    return error;
                }, c);
                return Task.CompletedTask;
            }, ct);
            await probe.ExecuteInTenantTransactionAsync(async c =>
            {
                secondRunning.SetResult();
                await childDone.Task;
            }, ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Contains("never overlap", Assert.IsType<InvalidOperationException>(await child!).Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("outliving-child"));
    }

    /// <summary>
    /// Review scenario A: the owner returns Commit while a child join it did not await is still inside its work. The
    /// executor takes the operation lease before the outcome, finds the child still running and refuses: no partial
    /// commit. The child's later writes fail too (its flow belongs to the ended transaction, EF-native ones included).
    /// </summary>
    [Fact]
    public async Task A_commit_while_a_child_join_is_still_running_is_refused_and_nothing_commits()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var entered = Gate();
        var release = Gate();
        Task? child = null;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            child = Task.Run(() => probe.ExecuteInTenantTransactionAsync(async c =>
            {
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "running-a" });
                await probe.SaveChangesAsync(c);
                entered.SetResult();
                await release.Task;
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "running-b" });
            }, CancellationToken.None), ct);
            await entered.Task;
            return TransactionOutcome.Commit(0); // the child is still running
        }, Ct));
        release.SetResult();
        await Record.ExceptionAsync(() => child!);

        Assert.Contains("aborted", error.Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("running-a"));
        Assert.Equal(0L, await Parents("running-b"));
    }

    /// <summary>A joined operation that returns while a child operation it started is still running disqualifies the
    /// transaction (that child would overlap whatever comes next).</summary>
    [Fact]
    public async Task An_operation_returning_while_its_child_still_runs_disqualifies_the_transaction()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var entered = Gate();
        var release = Gate();
        Task? child = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(async c =>
            {
                child = Task.Run(() => probe.ExecuteInTenantTransactionAsync(async c2 =>
                {
                    entered.SetResult();
                    await release.Task;
                }, c), c);
                await entered.Task; // returns with the child still inside its join
            }, ct);
            release.SetResult();
            await child!;
            await WriteAsync(probe, "after-unfinished-child", ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Parents("after-unfinished-child"));
    }

    /// <summary>A nested owner attempt from the owner's own flow is rejected; if the work swallows that and asks for a
    /// commit, the work it meant to do silently did not happen, so the transaction is refused.</summary>
    [Fact]
    public async Task A_swallowed_nested_owner_attempt_disqualifies_the_transaction()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, "nested-owner-outer", ct);
            var nested = await Record.ExceptionAsync(() => uow.ExecuteAsync(async c =>
            {
                await WriteAsync(probe, "nested-owner-inner", c);
                return TransactionOutcome.Commit(0);
            }, ct));
            Assert.IsType<InvalidOperationException>(nested);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Equal(0L, await Parents("nested-owner-outer"));
        Assert.Equal(0L, await Parents("nested-owner-inner"));
    }

    // ---------- C: incomplete enlistment ----------

    /// <summary>A second join while the first enlistment has not completed (the first is held inside its adoption): the
    /// operation lease rejects it (the pending-enlistment check itself is proven by the reentrant test below).</summary>
    [Fact]
    public async Task A_second_join_while_an_enlistment_is_incomplete_is_rejected_by_the_operation_lease()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var adopting = Gate();
        var release = Gate();
        _hook.DuringAdoption = async _ =>
        {
            adopting.SetResult();
            await release.Task;
        };
        Exception? rejected = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            var first = Task.Run(() => WriteAsync(probe, "incomplete-first", ct), ct);
            await adopting.Task; // the probe is recorded but not adopted yet
            rejected = await Record.ExceptionAsync(() => Task.Run(() => WriteAsync(probe, "incomplete-second", ct), ct));
            release.SetResult();
            await first;
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Contains("never overlap", Assert.IsType<InvalidOperationException>(rejected).Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("incomplete-first"));
        Assert.Equal(0L, await Parents("incomplete-second"));
    }

    /// <summary>A join of the same context from inside its own adoption (a nested call, so no lease conflict) must not
    /// treat the pending enlistment as joined.</summary>
    [Fact]
    public async Task A_reentrant_join_never_treats_a_pending_enlistment_as_joined()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        Exception? rejected = null;
        _hook.DuringAdoption = async p => rejected = await Record.ExceptionAsync(() => WriteAsync(p, "reentrant", Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, "reentrant-outer", ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        Assert.Contains("still being enlisted", Assert.IsType<InvalidOperationException>(rejected).Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("reentrant"));
        Assert.Equal(0L, await Parents("reentrant-outer"));
    }

    // ---------- D: delayed child flows ----------

    [Fact]
    public async Task A_delayed_child_of_an_ended_transaction_can_neither_join_a_later_one_nor_start_its_own()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var afterFirst = Gate();
        var duringSecond = Gate();
        Task<Exception?>? alone = null;
        Task<Exception?>? joining = null;

        await uow.ExecuteAsync(ct =>
        {
            // Two children that outlive the transaction which started them (fire-and-forget).
            alone = Task.Run(async () =>
            {
                await afterFirst.Task;
                return await Record.ExceptionAsync(() => WriteAsync(probe, "late-standalone", CancellationToken.None));
            });
            joining = Task.Run(async () =>
            {
                await duringSecond.Task;
                return await Record.ExceptionAsync(() => WriteAsync(probe, "late-join", CancellationToken.None));
            });
            return Task.FromResult(TransactionOutcome.Commit(0));
        }, Ct);

        afterFirst.SetResult(); // no transaction active: it must not start a standalone one
        Assert.Contains("has ended", Assert.IsType<InvalidOperationException>(await alone!).Message, StringComparison.Ordinal);

        var second = await uow.ExecuteAsync(async ct =>
        {
            duringSecond.SetResult(); // a later generation is active: it must not join it
            var lateError = await joining!;
            await WriteAsync(probe, "second-owner", ct);
            return TransactionOutcome.Commit(lateError);
        }, Ct);

        Assert.Contains("has ended", Assert.IsType<InvalidOperationException>(second).Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("late-standalone"));
        Assert.Equal(0L, await Parents("late-join"));
        Assert.Equal(1L, await Parents("second-owner")); // the later owner was not disqualified by the stray child
    }

    /// <summary>
    /// P1-D final review §3: a delayed child of transaction A uses a shared context directly (no join) while transaction B
    /// of the same scope has enlisted that context, so the command carries B's live transaction and scope marker. B's
    /// marker must not authorize A's flow: the command is refused before it reaches the provider, and the refusal does not
    /// disqualify B (it is not B's failure).
    /// </summary>
    [Theory]
    [InlineData("query", false)]
    [InlineData("query", true)]
    [InlineData("non-query", false)]
    [InlineData("non-query", true)]
    [InlineData("save-changes", false)]
    [InlineData("save-changes", true)]
    public async Task A_delayed_child_cannot_use_a_shared_context_directly_inside_a_later_transaction(string access, bool sync)
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var go = Gate();
        Task<Exception?>? child = null;

        await uow.ExecuteAsync(ct =>
        {
            child = Task.Run(async () =>
            {
                await go.Task; // transaction A has ended; B is active and has enlisted the same context
                return await Record.ExceptionAsync(() => DirectAsync(probe, access, sync));
            });
            return Task.FromResult(TransactionOutcome.Commit(0));
        }, Ct);

        var stale = await uow.ExecuteAsync(async ct =>
        {
            await WriteAsync(probe, "b-owner", ct); // probe now carries B's transaction and B's live scope marker
            go.SetResult();
            return TransactionOutcome.Commit(await child!);
        }, Ct);

        Assert.Contains("has ended", Assert.IsType<InvalidOperationException>(stale).Message, StringComparison.Ordinal);
        Assert.Equal(1L, await Parents("b-owner")); // B committed: neither touched nor disqualified by A's child
        Assert.Equal(0L, await Parents("stale-direct"));
    }

    private Task DirectAsync(ProbeDbContext probe, string access, bool sync)
    {
        switch (access)
        {
            case "query":
                return sync ? Task.FromResult(probe.Parents.ToList()) : probe.Parents.ToListAsync(CancellationToken.None);
            case "non-query":
                // If it ran inside B, it would rename B's row.
                return sync
                    ? Task.FromResult(probe.Database.ExecuteSql($"UPDATE tenancy_probe.parents SET name = 'stale-direct' WHERE name = 'b-owner'"))
                    : probe.Database.ExecuteSqlAsync($"UPDATE tenancy_probe.parents SET name = 'stale-direct' WHERE name = 'b-owner'", CancellationToken.None);
            default:
                probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "stale-direct" });
                return sync ? Task.FromResult(probe.SaveChanges()) : probe.SaveChangesAsync(CancellationToken.None);
        }
    }
}
