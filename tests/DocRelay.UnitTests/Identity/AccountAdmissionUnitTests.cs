using DocRelay.Identity.Application.Abuse;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// I04-SEC-01 AA-1 (design §6, §12 G-1): the per-key, per-process admission gate — at most two per (bucket, key), a third
/// refused at once, keys and buckets independent, release exactly once, bookkeeping removed at zero, and a concurrent
/// storm never exceeding the limit.
/// </summary>
public sealed class AccountAdmissionUnitTests
{
    [Fact]
    public void AA_1_two_per_key_a_third_is_refused_and_a_release_admits_again()
    {
        var gate = new AccountAdmission();
        var account = Guid.NewGuid();
        var first = gate.TryEnter(AdmissionBucket.Account, account);
        var second = gate.TryEnter(AdmissionBucket.Account, account);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(gate.TryEnter(AdmissionBucket.Account, account));
        Assert.Equal(2, gate.InFlight(AdmissionBucket.Account, account));

        first.Dispose();
        var third = gate.TryEnter(AdmissionBucket.Account, account);
        Assert.NotNull(third);
        Assert.Null(gate.TryEnter(AdmissionBucket.Account, account));
        second!.Dispose();
        third.Dispose();
        Assert.Equal(0, gate.Entries);
    }

    [Fact]
    public void AA_1_keys_and_buckets_are_independent()
    {
        var gate = new AccountAdmission();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var a1 = gate.TryEnter(AdmissionBucket.Account, a);
        using var a2 = gate.TryEnter(AdmissionBucket.Account, a);
        Assert.Null(gate.TryEnter(AdmissionBucket.Account, a));
        using var b1 = gate.TryEnter(AdmissionBucket.Account, b); // another account is unaffected
        using var v1 = gate.TryEnter(AdmissionBucket.Verification, a); // anonymous paths never take the Account slots
        using var v2 = gate.TryEnter(AdmissionBucket.Verification, a);
        Assert.NotNull(b1);
        Assert.NotNull(v1);
        Assert.NotNull(v2);
        Assert.Null(gate.TryEnter(AdmissionBucket.Verification, a));
        Assert.Equal(3, gate.Entries);
    }

    [Fact]
    public void AA_1_dispose_is_idempotent_and_the_entry_is_removed_at_zero()
    {
        var gate = new AccountAdmission();
        var account = Guid.NewGuid();
        var lease = gate.TryEnter(AdmissionBucket.Account, account)!;
        var other = gate.TryEnter(AdmissionBucket.Account, account)!;
        lease.Dispose();
        lease.Dispose(); // a second dispose must not release the other lease's slot
        Assert.Equal(1, gate.InFlight(AdmissionBucket.Account, account));
        Assert.NotNull(gate.TryEnter(AdmissionBucket.Account, account)); // exactly one slot was free
        Assert.Null(gate.TryEnter(AdmissionBucket.Account, account));
        other.Dispose();
        Assert.Equal(1, gate.InFlight(AdmissionBucket.Account, account));
    }

    [Fact]
    public async Task AA_1_a_concurrent_storm_never_exceeds_two_and_leaves_no_bookkeeping()
    {
        var gate = new AccountAdmission();
        var account = Guid.NewGuid();
        var concurrent = 0;
        var maximum = 0;
        var admitted = 0;
        using var start = new Barrier(16);
        // Dedicated threads, so the barrier never waits for thread-pool injection.
        var workers = Enumerable.Range(0, 16).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait(TestContext.Current.CancellationToken);
            for (var i = 0; i < 2_000; i++)
            {
                using var lease = gate.TryEnter(AdmissionBucket.Account, account);
                if (lease is null)
                {
                    continue;
                }

                Interlocked.Increment(ref admitted);
                var now = Interlocked.Increment(ref concurrent);
                int seen;
                while ((seen = Volatile.Read(ref maximum)) < now && Interlocked.CompareExchange(ref maximum, now, seen) != seen)
                {
                }

                Interlocked.Decrement(ref concurrent);
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(workers);

        Assert.InRange(maximum, 1, AccountAdmission.PerKeyLimit);
        Assert.True(admitted > 0);
        Assert.Equal(0, gate.Entries);
    }
}
