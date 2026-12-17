using System.Collections.Concurrent;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Admission;

/// <summary>
/// The coalescing preliminary lookup (T02 design §22.5; CO-1 to CO-7, LKP-1, LKP-4, LKP-5). Every underlying query is a
/// test-controlled task, so ordering is deterministic; time moves only through the manual clock.
/// </summary>
public sealed class MembershipLookupCoalescerTests
{
    private static readonly Guid X = Guid.CreateVersion7();
    private static readonly Guid Y = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Lookups
    {
        public ConcurrentQueue<(TaskCompletionSource<MembershipLookupResult> Answer, CancellationToken Token)> Calls { get; } = new();

        public int Count => Calls.Count;

        public Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> Func => (_, token) =>
        {
            var answer = new TaskCompletionSource<MembershipLookupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Calls.Enqueue((answer, token));
            return answer.Task;
        };

        public async Task<(TaskCompletionSource<MembershipLookupResult> Answer, CancellationToken Token)> NthAsync(int n)
        {
            for (var i = 0; i < 2000; i++)
            {
                if (Calls.Count >= n)
                {
                    return Calls.ElementAt(n - 1);
                }

                await Task.Yield();
                await Task.Delay(1, Ct);
            }

            throw new InvalidOperationException($"Underlying query {n} never started.");
        }
    }

    private static (MembershipLookupCoalescer Coalescer, ManualTimeProvider Clock) Create(Action<LookupOptions>? change = null)
    {
        var options = new AdmissionOptions();
        change?.Invoke(options.Lookup);
        var clock = new ManualTimeProvider();
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (new MembershipLookupCoalescer(scopes, Microsoft.Extensions.Options.Options.Create(options), clock), clock);
    }

    private static void AssertQuiescent(MembershipLookupCoalescer coalescer)
    {
        var s = coalescer.Snapshot();
        Assert.Equal((0, 0, 0, 0, 0, 0, 0, 0), (s.Entries, s.Running, s.Queued, s.Joiners, s.LaneRunning.Count, s.LaneQueued.Count, s.PrincipalEntries.Count, s.PrincipalJoiners.Count));
    }

    [Fact]
    public async Task CO_1_concurrent_requests_of_one_identity_share_one_underlying_query()
    {
        var (coalescer, _) = Create();
        var lookups = new Lookups();
        var calls = Enumerable.Range(0, 5).Select(_ => coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask()).ToList();
        var (answer, _) = await lookups.NthAsync(1);
        Assert.Equal(5, coalescer.Snapshot().Joiners);
        answer.SetResult(MembershipLookupResult.Member);
        Assert.All(await Task.WhenAll(calls), static k => Assert.Equal(AccountingKey.Workspace(X), k));
        Assert.Equal(1, lookups.Count);
        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_1_negative_control_without_coalescing_the_extra_requests_fall_back_to_U()
    {
        var (coalescer, _) = Create(o => o.JoinersPerEntry = 1);
        var lookups = new Lookups();
        var calls = Enumerable.Range(0, 5).Select(_ => coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask()).ToList();
        (await lookups.NthAsync(1)).Answer.SetResult(MembershipLookupResult.Member);
        var keys = await Task.WhenAll(calls);
        Assert.Equal(4, keys.Count(static k => k.IsUnattributed)); // a member's concurrent requests lose their attribution
    }

    [Fact]
    public async Task CO_2_different_identities_never_share_a_result()
    {
        var (coalescer, _) = Create(o => { o.Permits = 4; o.LaneRunning = 2; });
        var (forAX, forAY, forBX) = (new Lookups(), new Lookups(), new Lookups()); // one query source per identity
        var aX = coalescer.ResolveAsync("a", X, forAX.Func, Ct).AsTask();
        var aY = coalescer.ResolveAsync("a", Y, forAY.Func, Ct).AsTask();
        var bX = coalescer.ResolveAsync("b", X, forBX.Func, Ct).AsTask();
        (await forAX.NthAsync(1)).Answer.SetResult(MembershipLookupResult.Member);
        (await forAY.NthAsync(1)).Answer.SetResult(MembershipLookupResult.NotMember);
        (await forBX.NthAsync(1)).Answer.SetResult(MembershipLookupResult.Failed);
        Assert.Equal(AccountingKey.Workspace(X), await aX);
        Assert.True((await aY).IsUnattributed);
        Assert.True((await bX).IsUnattributed);
        Assert.Equal((1, 1, 1), (forAX.Count, forAY.Count, forBX.Count)); // three separate queries, never shared
        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_3_one_caller_cancelling_affects_neither_the_others_nor_the_query()
    {
        var (coalescer, _) = Create();
        var lookups = new Lookups();
        using var leaving = new CancellationTokenSource();
        var first = coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask();
        var second = coalescer.ResolveAsync("a", X, lookups.Func, leaving.Token).AsTask();
        var third = coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask();
        var (answer, token) = await lookups.NthAsync(1);
        await leaving.CancelAsync();
        Assert.True((await second).IsUnattributed);
        Assert.False(token.IsCancellationRequested);
        Assert.Equal(2, coalescer.Snapshot().Joiners);
        answer.SetResult(MembershipLookupResult.Member);
        Assert.Equal(AccountingKey.Workspace(X), await first);
        Assert.Equal(AccountingKey.Workspace(X), await third);
        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_4_an_abandoned_query_keeps_its_capacity_until_it_ends()
    {
        var (coalescer, clock) = Create();
        var lookups = new Lookups();
        var w = coalescer.ResolveAsync("w", X, lookups.Func, Ct).AsTask();
        var (hung, _) = await lookups.NthAsync(1);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.True((await w).IsUnattributed); // the caller falls back at its own deadline
        Assert.Equal(1, coalescer.Snapshot().Running); // the permit, lane place and principal entry are still held
        var sameLane = coalescer.ResolveAsync("w2", X, lookups.Func, Ct).AsTask(); // X's lane is still running: queued
        var other = coalescer.ResolveAsync("y", Y, lookups.Func, Ct).AsTask(); // another workspace gets the second permit
        var (yAnswer, _) = await lookups.NthAsync(2);
        yAnswer.SetResult(MembershipLookupResult.Member);
        Assert.Equal(AccountingKey.Workspace(Y), await other);
        Assert.Equal(2, lookups.Count); // w2 has not started while the abandoned query runs
        hung.SetResult(MembershipLookupResult.Member); // the abandoned query ends: its capacity is released once
        var (w2Answer, _) = await lookups.NthAsync(3);
        w2Answer.SetResult(MembershipLookupResult.Member);
        Assert.Equal(AccountingKey.Workspace(X), await sameLane);
        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_5_entries_and_joiners_are_bounded_and_the_creator_counts()
    {
        var (coalescer, clock) = Create(o => { o.Queue = 2; o.LaneQueued = 1; });
        var lookups = new Lookups();
        var started = new List<Task<AccountingKey>>
        {
            coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask(),
            coalescer.ResolveAsync("b", Y, lookups.Func, Ct).AsTask(),
        };
        await lookups.NthAsync(2); // both permits running
        started.Add(coalescer.ResolveAsync("c", X, lookups.Func, Ct).AsTask()); // queued in X's lane
        Assert.True((await coalescer.ResolveAsync("d", X, lookups.Func, Ct)).IsUnattributed); // lane queue full
        started.Add(coalescer.ResolveAsync("e", Y, lookups.Func, Ct).AsTask()); // queued in Y's lane (queue now 2)
        Assert.True((await coalescer.ResolveAsync("f", Guid.CreateVersion7(), lookups.Func, Ct)).IsUnattributed); // global queue full
        Assert.Equal(1, coalescer.FallbackCount(LookupFallbackReason.Lane));
        Assert.Equal(1, coalescer.FallbackCount(LookupFallbackReason.QueueFull));
        var joiners = Enumerable.Range(0, 7).Select(_ => coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask()).ToList(); // 1 + 7 = 8
        Assert.True((await coalescer.ResolveAsync("a", X, lookups.Func, Ct)).IsUnattributed); // ninth joiner
        Assert.True(coalescer.Snapshot().Joiners <= 12);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await Task.WhenAll(started.Concat(joiners));
        foreach (var call in lookups.Calls)
        {
            call.Answer.TrySetResult(MembershipLookupResult.Member);
        }

        for (var i = 0; i < 2000 && coalescer.Snapshot().Entries > 0; i++)
        {
            await Task.Delay(1, Ct); // the underlying tasks complete on the thread pool
            foreach (var call in lookups.Calls)
            {
                call.Answer.TrySetResult(MembershipLookupResult.Member);
            }
        }

        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_5_a_principal_has_at_most_two_entries_and_sixteen_joiners()
    {
        var (coalescer, clock) = Create(o => { o.Permits = 8; o.Queue = 32; o.LaneRunning = 1; });
        var lookups = new Lookups();
        var calls = new List<Task<AccountingKey>>
        {
            coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask(),
            coalescer.ResolveAsync("a", Y, lookups.Func, Ct).AsTask(),
        };
        Assert.True((await coalescer.ResolveAsync("a", Guid.CreateVersion7(), lookups.Func, Ct)).IsUnattributed); // third entry
        for (var i = 0; i < 7; i++)
        {
            calls.Add(coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask());
            calls.Add(coalescer.ResolveAsync("a", Y, lookups.Func, Ct).AsTask());
        }

        Assert.Equal(16, coalescer.Snapshot().PrincipalJoiners["a"]);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await Task.WhenAll(calls);
        await lookups.NthAsync(2); // both entries' queries have started (they run on the thread pool; under load they start late)
        foreach (var call in lookups.Calls)
        {
            call.Answer.TrySetResult(MembershipLookupResult.Member);
        }

        for (var i = 0; i < 2000 && coalescer.Snapshot().Entries > 0; i++)
        {
            await Task.Delay(1, Ct);
        }

        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_6_no_completed_result_is_reused()
    {
        var (coalescer, _) = Create();
        var lookups = new Lookups();
        var first = coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask();
        (await lookups.NthAsync(1)).Answer.SetResult(MembershipLookupResult.Member);
        Assert.Equal(AccountingKey.Workspace(X), await first);
        var second = coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask(); // membership revoked meanwhile
        (await lookups.NthAsync(2)).Answer.SetResult(MembershipLookupResult.NotMember);
        Assert.True((await second).IsUnattributed);
        Assert.Equal(2, lookups.Count);
        Assert.Equal(1, coalescer.FallbackCount(LookupFallbackReason.NotMember));
        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_7_the_last_joiner_leaving_a_queued_entry_removes_it_without_a_query()
    {
        var (coalescer, clock) = Create(o => o.Permits = 2);
        var lookups = new Lookups();
        var a = coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask();
        var b = coalescer.ResolveAsync("b", Y, lookups.Func, Ct).AsTask();
        await lookups.NthAsync(2);
        var queued = coalescer.ResolveAsync("c", Guid.CreateVersion7(), lookups.Func, Ct).AsTask();
        Assert.Equal(1, coalescer.Snapshot().Queued);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await Task.WhenAll(a, b, queued);
        Assert.Equal(0, coalescer.Snapshot().Queued);
        foreach (var call in lookups.Calls)
        {
            call.Answer.SetResult(MembershipLookupResult.Member);
        }

        for (var i = 0; i < 2000 && coalescer.Snapshot().Entries > 0; i++)
        {
            await Task.Delay(1, Ct);
        }

        Assert.Equal(2, lookups.Count); // the removed entry never ran
        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task CO_7_join_against_completion_is_consistent()
    {
        for (var round = 0; round < 100; round++)
        {
            var (coalescer, _) = Create();
            var lookups = new Lookups();
            var first = coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask();
            var (answer, _) = await lookups.NthAsync(1);
            var racing = Task.Run(() => coalescer.ResolveAsync("a", X, lookups.Func, Ct).AsTask(), Ct);
            answer.SetResult(MembershipLookupResult.Member);
            Assert.Equal(AccountingKey.Workspace(X), await first);
            if (lookups.Count == 2 || await Task.WhenAny(racing, Task.Delay(50, Ct)) != racing)
            {
                (await lookups.NthAsync(2)).Answer.TrySetResult(MembershipLookupResult.Member);
            }

            Assert.Equal(AccountingKey.Workspace(X), await racing); // either joined before removal or ran its own query
            AssertQuiescent(coalescer);
        }
    }

    [Fact]
    public async Task LKP_1_a_lane_holds_one_running_entry_so_another_workspace_finds_a_permit()
    {
        var (coalescer, clock) = Create();
        var lookups = new Lookups();
        var wCalls = Enumerable.Range(0, 9).Select(i => coalescer.ResolveAsync($"w{i}", X, lookups.Func, Ct).AsTask()).ToList();
        await lookups.NthAsync(1);
        Assert.Equal((1, 8), (coalescer.Snapshot().Running, coalescer.Snapshot().Queued));
        Assert.True((await coalescer.ResolveAsync("w9", X, lookups.Func, Ct)).IsUnattributed); // lane full: immediate fallback
        var y = coalescer.ResolveAsync("y", Y, lookups.Func, Ct).AsTask();
        (await lookups.NthAsync(2)).Answer.SetResult(MembershipLookupResult.Member);
        Assert.Equal(AccountingKey.Workspace(Y), await y);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await Task.WhenAll(wCalls);
        foreach (var call in lookups.Calls)
        {
            call.Answer.TrySetResult(MembershipLookupResult.Member);
        }

        for (var i = 0; i < 2000 && coalescer.Snapshot().Entries > 0; i++)
        {
            await Task.Delay(1, Ct);
            foreach (var call in lookups.Calls)
            {
                call.Answer.TrySetResult(MembershipLookupResult.Member);
            }
        }

        AssertQuiescent(coalescer);
    }

    [Fact]
    public async Task LKP_1_negative_control_without_the_lane_one_workspace_holds_both_permits()
    {
        var (coalescer, clock) = Create(o => { o.LaneRunning = 2; o.Permits = 2; });
        var lookups = new Lookups();
        var w = new[] { coalescer.ResolveAsync("w0", X, lookups.Func, Ct).AsTask(), coalescer.ResolveAsync("w1", X, lookups.Func, Ct).AsTask() };
        await lookups.NthAsync(2);
        var y = coalescer.ResolveAsync("y", Y, lookups.Func, Ct).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.True((await y).IsUnattributed); // Y's member is pushed into U
        foreach (var call in lookups.Calls)
        {
            call.Answer.TrySetResult(MembershipLookupResult.Member);
        }

        await Task.WhenAll(w);
    }
}
