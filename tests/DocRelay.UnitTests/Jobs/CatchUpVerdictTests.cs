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

        return new CatchUpStatus(set, all, setWorkspaces);
    }

    private static CatchUpVerificationTotals Totals(long verified = 3, bool failed = false, long setInbox = 6, long withoutEffect = 0, long withoutInbox = 0) =>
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

    /// <summary>BF-13: every set workspace must be verified; a capped or failed verification is not complete.</summary>
    [Fact]
    public void Condition_2_coverage_every_set_workspace_verified()
    {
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
}
