using System.Diagnostics.Metrics;
using DocRelay.Identity.Application.Abuse;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// I04-SEC-01 AA-1 (design §6, §12 G-1): the per-key, per-process admission gate — at most two per (bucket, key), a third
/// refused at once, keys and buckets independent, release exactly once, bookkeeping removed at zero, and a concurrent
/// storm never exceeding the limit.
/// </summary>
public sealed class AccountAdmissionUnitTests
{
    /// <summary>A test-local meter factory (its meters are scoped to it, so parallel tests never see each other).</summary>
    private static IMeterFactory Meters() => new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();

    [Fact]
    public void AA_1_two_per_key_a_third_is_refused_and_a_release_admits_again()
    {
        var gate = new AccountAdmission(Meters());
        var account = Guid.NewGuid();
        var first = gate.TryEnter(AdmissionOperation.StepUp, account);
        var second = gate.TryEnter(AdmissionOperation.StepUp, account);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(gate.TryEnter(AdmissionOperation.StepUp, account));
        Assert.Equal(2, gate.InFlight(AdmissionBucket.Account, account));

        first.Dispose();
        var third = gate.TryEnter(AdmissionOperation.StepUp, account);
        Assert.NotNull(third);
        Assert.Null(gate.TryEnter(AdmissionOperation.StepUp, account));
        second!.Dispose();
        third.Dispose();
        Assert.Equal(0, gate.Entries);
    }

    [Fact]
    public void AA_1_keys_and_buckets_are_independent()
    {
        var gate = new AccountAdmission(Meters());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var a1 = gate.TryEnter(AdmissionOperation.StepUp, a);
        using var a2 = gate.TryEnter(AdmissionOperation.StepUp, a);
        Assert.Null(gate.TryEnter(AdmissionOperation.StepUp, a));
        using var b1 = gate.TryEnter(AdmissionOperation.SignIn, b); // another account is unaffected
        using var v1 = gate.TryEnter(AdmissionOperation.VerifyEmail, a); // anonymous paths never take the Account slots
        using var v2 = gate.TryEnter(AdmissionOperation.VerifyEmail, a);
        Assert.NotNull(b1);
        Assert.NotNull(v1);
        Assert.NotNull(v2);
        Assert.Null(gate.TryEnter(AdmissionOperation.VerifyEmail, a));
        Assert.Equal(3, gate.Entries);
    }

    [Fact]
    public void AA_1_dispose_is_idempotent_and_the_entry_is_removed_at_zero()
    {
        var gate = new AccountAdmission(Meters());
        var account = Guid.NewGuid();
        var lease = gate.TryEnter(AdmissionOperation.StepUp, account)!;
        var other = gate.TryEnter(AdmissionOperation.StepUp, account)!;
        lease.Dispose();
        lease.Dispose(); // a second dispose must not release the other lease's slot
        Assert.Equal(1, gate.InFlight(AdmissionBucket.Account, account));
        Assert.NotNull(gate.TryEnter(AdmissionOperation.StepUp, account)); // exactly one slot was free
        Assert.Null(gate.TryEnter(AdmissionOperation.StepUp, account));
        other.Dispose();
        Assert.Equal(1, gate.InFlight(AdmissionBucket.Account, account));
    }

    [Fact]
    public async Task AA_1_a_concurrent_storm_never_exceeds_two_and_leaves_no_bookkeeping()
    {
        var gate = new AccountAdmission(Meters());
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
                using var lease = gate.TryEnter(AdmissionOperation.StepUp, account);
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

    [Fact]
    public void AA_1_revocation_is_a_separate_bucket_from_account_operations()
    {
        var gate = new AccountAdmission(Meters());
        var account = Guid.NewGuid();
        using var s1 = gate.TryEnter(AdmissionOperation.StepUp, account);
        using var s2 = gate.TryEnter(AdmissionOperation.DisableMfa, account);
        Assert.Null(gate.TryEnter(AdmissionOperation.SignIn, account)); // Account full
        using var r1 = gate.TryEnter(AdmissionOperation.SignOut, account); // I-R6: Revocation unaffected
        using var r2 = gate.TryEnter(AdmissionOperation.RevokeSession, account);
        Assert.NotNull(r1);
        Assert.NotNull(r2);
        Assert.Null(gate.TryEnter(AdmissionOperation.SignOut, account)); // I-R3
        Assert.Equal(2, gate.InFlight(AdmissionBucket.Revocation, account));
        Assert.Equal(AdmissionBucket.Revocation, AccountAdmission.BucketOf(AdmissionOperation.RevokeSession));
        Assert.Equal(AdmissionBucket.Account, AccountAdmission.BucketOf(AdmissionOperation.Refresh));
        Assert.Equal(AdmissionBucket.Verification, AccountAdmission.BucketOf(AdmissionOperation.Reissue));
        Assert.Throws<ArgumentOutOfRangeException>(() => gate.TryEnter((AdmissionOperation)42, account));
    }

    /// <summary>T-12 (I-R5): each refusal adds exactly 1 with only {operation, bucket}; admissions add nothing; no key in tags.</summary>
    [Fact]
    public void T_12_refusals_are_counted_with_closed_tags_and_never_the_key()
    {
        var meters = Meters();
        var gate = new AccountAdmission(meters);
        var account = Guid.NewGuid();
        var measurements = new List<(long Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument.Name == AccountAdmission.RefusalsInstrument)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => measurements.Add((value, tags.ToArray())));
        listener.Start();

        using var a1 = gate.TryEnter(AdmissionOperation.SignOut, account);
        using var a2 = gate.TryEnter(AdmissionOperation.RevokeSession, account);
        Assert.Empty(measurements); // admissions are not counted
        Assert.Null(gate.TryEnter(AdmissionOperation.RevokeSession, account));
        Assert.Null(gate.TryEnter(AdmissionOperation.SignOut, account));

        Assert.Equal(2, measurements.Count);
        Assert.All(measurements, static m => Assert.Equal(1, m.Value));
        Assert.Equal(["revoke_session", "sign_out"], measurements.Select(static m => (string)m.Tags.Single(t => t.Key == "operation").Value!).Order());
        Assert.All(measurements, m =>
        {
            Assert.Equal(["bucket", "operation"], m.Tags.Select(static t => t.Key).Order());
            Assert.Equal("revocation", m.Tags.Single(static t => t.Key == "bucket").Value);
            Assert.DoesNotContain(m.Tags, t => Equals(t.Value, account) || Equals(t.Value?.ToString(), account.ToString()));
        });
    }
}
