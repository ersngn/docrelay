using DocRelay.BuildingBlocks.Infrastructure.Jobs;

namespace DocRelay.UnitTests.Jobs;

/// <summary>
/// U01 design §5.4.8: the pass verdict holds only when every condition holds; each condition alone makes it false (BF-1, BF-9,
/// BF-10, BF-13 and the late-commit settle window). The database-backed rows build these facts from real catch-up passes.
/// </summary>
public sealed class CatchUpVerdictTests
{
    private static readonly DateTimeOffset Cutover = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Settled = Cutover + ConsumerCatchUp.SettleWindow;

    private static CatchUpStatus Status(long recorded = 6, long setWorkspaces = 3, (CatchUpBucket Bucket, long Count, bool InSet)? extra = null)
    {
        var set = new Dictionary<CatchUpBucket, long> { [CatchUpBucket.Recorded] = recorded };
        var all = new Dictionary<CatchUpBucket, long> { [CatchUpBucket.Recorded] = recorded + 2 };
        if (extra is { } e)
        {
            all[e.Bucket] = all.GetValueOrDefault(e.Bucket) + e.Count;
            if (e.InSet)
            {
                set[e.Bucket] = set.GetValueOrDefault(e.Bucket) + e.Count;
            }
        }

        return new CatchUpStatus(set, all, setWorkspaces, setWorkspaces + 1);
    }

    private static CatchUpVerificationTotals Totals(long verified = 4, bool failed = false, long setInbox = 6, long withoutEffect = 0, long withoutInbox = 0) =>
        new(verified, failed, setInbox, withoutEffect, withoutInbox);

    [Fact]
    public void All_conditions_hold_complete() => Assert.True(CatchUpVerdict.IsComplete(Status(), Totals(), Settled, Cutover));

    [Theory]
    [InlineData(CatchUpBucket.Unpublished)] // BF-1: a dead publish leaves the outbox row pending
    [InlineData(CatchUpBucket.Pending)] // BF-1: a failed delivery is retrying, not terminal
    [InlineData(CatchUpBucket.Dead)]
    [InlineData(CatchUpBucket.Missing)]
    [InlineData(CatchUpBucket.Anomalous)]
    public void Condition_1_any_set_row_not_recorded_is_not_complete(CatchUpBucket bucket) =>
        Assert.False(CatchUpVerdict.IsComplete(Status(extra: (bucket, 1, true)), Totals(), Settled, Cutover));

    /// <summary>BF-10: outside the set (a skew row at or after C), missing or anomalous still blocks; pending there is normal consumption.</summary>
    [Fact]
    public void Condition_1_missing_or_anomalous_outside_the_set_is_not_complete()
    {
        Assert.False(CatchUpVerdict.IsComplete(Status(extra: (CatchUpBucket.Missing, 1, false)), Totals(), Settled, Cutover));
        Assert.False(CatchUpVerdict.IsComplete(Status(extra: (CatchUpBucket.Anomalous, 1, false)), Totals(), Settled, Cutover));
        Assert.True(CatchUpVerdict.IsComplete(Status(extra: (CatchUpBucket.Pending, 1, false)), Totals(), Settled, Cutover));
    }

    /// <summary>BF-9: consistent buckets with every set row recorded, yet the tenant set check finds a mismatch.</summary>
    [Fact]
    public void Condition_2_a_tenant_effect_mismatch_is_not_complete()
    {
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(withoutEffect: 1), Settled, Cutover));
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(withoutInbox: 1), Settled, Cutover));
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(setInbox: 5), Settled, Cutover));
    }

    /// <summary>
    /// BF-13 and U01-R1: every workspace with a row of the type must be verified, not only the set's (Status: 3 set workspaces,
    /// 4 in all); a capped, set-only or failed verification is not complete.
    /// </summary>
    [Fact]
    public void Condition_2_coverage_every_workspace_verified()
    {
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(verified: 3), Settled, Cutover)); // set-only coverage
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(verified: 2), Settled, Cutover));
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(failed: true), Settled, Cutover));
    }

    /// <summary>
    /// Code review M-1 (a cutover instant set too early): a dead delivery or a dead publish blocks completion even outside the
    /// set; only an explicit owner acceptance of the listed counts can close it, never the verdict.
    /// </summary>
    [Fact]
    public void Dead_deliveries_or_publishes_anywhere_are_not_complete()
    {
        Assert.False(CatchUpVerdict.IsComplete(Status(extra: (CatchUpBucket.Dead, 1, false)), Totals(), Settled, Cutover));
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals() with { DeadPublishes = 1 }, Settled, Cutover));
    }

    /// <summary>Late commits: within the settle window after C a pass never reports completion.</summary>
    [Fact]
    public void A_pass_inside_the_settle_window_is_not_complete() =>
        Assert.False(CatchUpVerdict.IsComplete(Status(), Totals(), Settled - TimeSpan.FromSeconds(1), Cutover));

    [Fact]
    public void The_settle_window_exceeds_the_runtime_transaction_and_commit_bounds() =>
        Assert.True(ConsumerCatchUp.SettleWindow > TimeSpan.FromSeconds(60 + 20));

    /// <summary>
    /// The set bound (PostgreSQL 17 has no UUIDv7 timestamp function): every v7 id of a millisecond before the cutover's sorts
    /// below it, ids of the cutover's own millisecond too (rounded up: the set only grows), later ones above.
    /// </summary>
    [Fact]
    public void The_cutover_bound_orders_v7_ids_by_their_millisecond()
    {
        var cutover = new DateTimeOffset(2026, 12, 21, 12, 0, 0, 500, TimeSpan.Zero).AddTicks(1234);
        var bound = CatchUpQueries.CutoverBound(cutover);
        static string Bytes(Guid g) => // PostgreSQL compares uuids bytewise (big-endian)
            Convert.ToHexString(g.ToByteArray(bigEndian: true));
        Assert.Equal(7, bound.Version);
        for (var i = 0; i < 200; i++)
        {
            Assert.True(string.CompareOrdinal(Bytes(Guid.CreateVersion7(cutover.AddMilliseconds(-1))), Bytes(bound)) < 0);
            Assert.True(string.CompareOrdinal(Bytes(Guid.CreateVersion7(cutover)), Bytes(bound)) < 0);
            Assert.True(string.CompareOrdinal(Bytes(Guid.CreateVersion7(cutover.AddMilliseconds(1))), Bytes(bound)) >= 0);
        }

        Assert.Equal(cutover.ToUnixTimeMilliseconds() + 1, Convert.ToInt64(Bytes(bound)[..12], 16));
    }

    /// <summary>
    /// U01-R3: the exact bound. For a cutover inside millisecond M the bound is the minimum UUIDv7 of M + 1
    /// (<c>{M+1 as 48-bit hex}-7000-8000-000000000000</c>); the last UUIDv7 of M (<c>…-7fff-bfff-ffffffffffff</c>) sorts below it
    /// and the first of M + 1 (the bound itself) does not. A cutover exactly on a millisecond rounds up the same way.
    /// </summary>
    [Theory]
    [InlineData(1_798_000_000_123L, 0)]
    [InlineData(1_798_000_000_123L, 9_999)] // the last tick of the millisecond
    public void The_cutover_bound_is_the_minimum_uuidv7_of_the_next_millisecond(long milliseconds, int ticks)
    {
        var cutover = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).AddTicks(ticks);
        var next = (milliseconds + 1).ToString("x12", System.Globalization.CultureInfo.InvariantCulture);
        var current = milliseconds.ToString("x12", System.Globalization.CultureInfo.InvariantCulture);
        var bound = CatchUpQueries.CutoverBound(cutover);

        Assert.Equal($"{next[..8]}-{next[8..]}-7000-8000-000000000000", bound.ToString("D"));
        var lastOfCurrent = Guid.Parse($"{current[..8]}-{current[8..]}-7fff-bfff-ffffffffffff");
        var firstOfNext = Guid.Parse($"{next[..8]}-{next[8..]}-7000-8000-000000000000");
        static string Bytes(Guid g) => Convert.ToHexString(g.ToByteArray(bigEndian: true)); // PostgreSQL's bytewise order
        Assert.True(string.CompareOrdinal(Bytes(lastOfCurrent), Bytes(bound)) < 0);
        Assert.Equal(0, string.CompareOrdinal(Bytes(firstOfNext), Bytes(bound)));
        Assert.Equal((7, 0x80), (bound.Version, bound.ToByteArray(bigEndian: true)[8]));
    }
}
