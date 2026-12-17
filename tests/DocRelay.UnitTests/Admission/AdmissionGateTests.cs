using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Admission;

/// <summary>
/// The admission gate (T02 design §10.3, §10.8, §21.5 B, §22.4–§22.6, §22.10) with a deterministic clock and small, readable
/// numbers: M 100, R_top 20, P_cap 20, P_u 20, W_cap 40, U_cap 40 (the illustrative 20/40/40 shares). Each fairness test has a
/// negative control: the same scenario with the bound removed must fail the guarantee (the bound is what provides it).
/// Mutation-only controls (code changes such as counting per category) run in step S9 on fresh builds.
/// </summary>
public sealed class AdmissionGateTests
{
    private const string Pool = "templates";
    private static readonly Guid W = Guid.CreateVersion7();
    private static readonly Guid X = Guid.CreateVersion7();
    private static readonly AccountingKey U = AccountingKey.Unattributed;
    private static AccountingKey Ws(Guid id) => AccountingKey.Workspace(id);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AdmissionPoolOptions Options(Action<AdmissionPoolOptions>? change = null)
    {
        var o = new AdmissionPoolOptions
        {
            BudgetBytes = 100,
            LargestReservationBytes = 20,
            PrincipalBytes = 20,
            PrincipalUnattributedBytes = 20,
            WorkspaceBytes = 40,
            UnattributedBytes = 40,
            LargeReservationThresholdBytes = 1000,
        };
        change?.Invoke(o);
        return o;
    }

    private sealed class Probe : IAdmissionGateObserver
    {
        public List<AdmissionPoolSnapshot> Changes { get; } = [];

        public void Changed(string pool, AdmissionPoolSnapshot snapshot)
        {
            lock (Changes)
            {
                Changes.Add(snapshot);
            }
        }
    }

    private static (ResourceAdmissionGate Gate, ManualTimeProvider Clock, Probe Probe) Gate(AdmissionPoolOptions? pool = null)
    {
        var options = new AdmissionOptions();
        options.Pools[Pool] = pool ?? Options();
        var clock = new ManualTimeProvider();
        var probe = new Probe();
        return (new ResourceAdmissionGate(Microsoft.Extensions.Options.Options.Create(options), clock, probe), clock, probe);
    }

    private static async Task<(AdmissionOutcome Outcome, IAdmissionReservation? Reservation)> Bytes(
        ResourceAdmissionGate gate, string principal, AccountingKey key, long bytes) =>
        await gate.AcquireAsync(new AdmissionRequest(Pool, principal, key, bytes), Ct);

    private static void AssertQuiescent(ResourceAdmissionGate gate)
    {
        var s = gate.Snapshot(Pool);
        Assert.Equal((0L, 0L, 0, 0, 0, 0, 0, 0), (s.Bytes, s.UnattributedBytes, s.Slots, s.MetadataSlots, s.ByteWaiters, s.SlotWaiters, s.PrincipalEntries, s.WorkspaceEntries));
    }

    // ---------- ADM-4, ADM-12 (idle feasibility, gate level) ----------

    [Fact]
    public async Task ADM_4_a_reservation_is_released_exactly_once_and_the_maps_are_emptied()
    {
        var (gate, _, _) = Gate();
        var (outcome, reservation) = await Bytes(gate, "a", Ws(W), 20);
        Assert.Equal(AdmissionOutcome.Granted, outcome);
        reservation!.Dispose();
        reservation.Dispose(); // forced double dispose
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ADM_12_a_maximal_request_is_admitted_on_an_idle_process_attributed_or_unattributed()
    {
        var (gate, _, _) = Gate();
        var attributed = await Bytes(gate, "a", Ws(W), 20);
        var unattributed = await Bytes(gate, "b", U, 20);
        Assert.Equal((AdmissionOutcome.Granted, AdmissionOutcome.Granted), (attributed.Outcome, unattributed.Outcome));
        attributed.Reservation!.Dispose();
        unattributed.Reservation!.Dispose();
        AssertQuiescent(gate);
    }

    // ---------- UF-1, UF-1b: principal limits inside U and across categories ----------

    [Fact]
    public async Task UF_1_one_principal_cannot_fill_the_unattributed_bytes()
    {
        var (gate, _, _) = Gate();
        var a = await Bytes(gate, "a", U, 20);
        Assert.Equal(AdmissionOutcome.Granted, a.Outcome);
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "a", U, 1)).Outcome); // own P_u: 429
        var b = await Bytes(gate, "b", U, 20); // another eligible unattributed principal gets R_top (FEAS-8)
        Assert.Equal(AdmissionOutcome.Granted, b.Outcome);
        a.Reservation!.Dispose();
        b.Reservation!.Dispose();
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task UF_1_negative_control_without_the_principal_U_share_one_principal_fills_U()
    {
        var (gate, clock, _) = Gate(Options(o => { o.PrincipalUnattributedBytes = 40; o.PrincipalBytes = 40; }));
        var a1 = await Bytes(gate, "a", U, 20);
        var a2 = await Bytes(gate, "a", U, 20);
        var b = gate.AcquireAsync(new AdmissionRequest(Pool, "b", U, 20), Ct).AsTask();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await b).Outcome); // the guarantee is gone
        a1.Reservation!.Dispose();
        a2.Reservation!.Dispose();
    }

    [Fact]
    public async Task UF_1b_principal_bytes_count_across_both_categories()
    {
        var (gate, _, _) = Gate(Options(o => o.PrincipalBytes = 30));
        var attributed = await Bytes(gate, "a", Ws(W), 20);
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "a", U, 11)).Outcome); // 20 + 11 > P_cap 30
        var fits = await Bytes(gate, "a", U, 10);
        Assert.Equal(AdmissionOutcome.Granted, fits.Outcome);
        attributed.Reservation!.Dispose();
        fits.Reservation!.Dispose();
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task Large_reservations_are_limited_to_two_per_principal()
    {
        var (gate, _, _) = Gate(Options(o => o.LargeReservationThresholdBytes = 5));
        var first = await Bytes(gate, "a", Ws(W), 6);
        var second = await Bytes(gate, "a", Ws(W), 6);
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "a", Ws(W), 6)).Outcome);
        var small = await Bytes(gate, "a", Ws(W), 2);
        Assert.Equal(AdmissionOutcome.Granted, small.Outcome);
        first.Reservation!.Dispose();
        second.Reservation!.Dispose();
        small.Reservation!.Dispose();
        AssertQuiescent(gate);
    }

    // ---------- ADM-7c, ADM-7d, ADM-7e: workspace fairness with U (gate level) ----------

    [Fact]
    public async Task ADM_7c_7d_a_multi_member_workspace_under_fallback_holds_at_most_U_and_another_workspace_progresses()
    {
        var (gate, clock, probe) = Gate();
        var attempts = Enumerable.Range(0, 6).Select(i => gate.AcquireAsync(new AdmissionRequest(Pool, $"w{i}", U, 20), Ct).AsTask()).ToList();
        var x0 = await Bytes(gate, "x0", Ws(X), 20); // while W's fallbacks wait, X is granted at once
        Assert.Equal(AdmissionOutcome.Granted, x0.Outcome);
        x0.Reservation!.Dispose();
        clock.Advance(TimeSpan.FromSeconds(2));
        var results = await Task.WhenAll(attempts);
        var held = results.Where(static r => r.Reservation is not null).Select(static r => r.Reservation!).ToList();
        Assert.Equal(2, held.Count); // U_cap 40 / 20; the other four timed out (503)
        Assert.Equal(4, results.Count(static r => r.Outcome == AdmissionOutcome.TimedOut));
        Assert.All(probe.Changes, s => Assert.True(s.UnattributedBytes <= 40 && s.Bytes <= 100));
        var x = await Bytes(gate, "x", Ws(X), 20); // another verified workspace gets R_top at once (FEAS-7)
        Assert.Equal(AdmissionOutcome.Granted, x.Outcome);
        x.Reservation!.Dispose();
        held.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ADM_7d_negative_control_with_principal_only_fallback_the_workspace_takes_everything()
    {
        var (gate, clock, _) = Gate(Options(o => o.UnattributedBytes = 100));
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            held.Add((await Bytes(gate, $"w{i}", U, 20)).Reservation!);
        }

        var x = gate.AcquireAsync(new AdmissionRequest(Pool, "x", Ws(X), 20), Ct).AsTask();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await x).Outcome);
        held.ForEach(static r => r.Dispose());
    }

    [Fact]
    public async Task ADM_7e_attributed_and_unattributed_together_stay_within_W_cap_plus_U_cap()
    {
        var (gate, _, _) = Gate();
        var held = new List<IAdmissionReservation>
        {
            (await Bytes(gate, "w1", Ws(W), 20)).Reservation!,
            (await Bytes(gate, "w2", Ws(W), 20)).Reservation!,
            (await Bytes(gate, "w3", U, 20)).Reservation!,
            (await Bytes(gate, "w4", U, 20)).Reservation!,
        };
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "w5", Ws(W), 20)).Outcome); // W at its cap: 429 (members)
        var x = await Bytes(gate, "x", Ws(X), 20);
        Assert.Equal(AdmissionOutcome.Granted, x.Outcome);
        x.Reservation!.Dispose();
        held.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ADM_7e_negative_control_without_the_workspace_byte_cap_one_workspace_reaches_M()
    {
        var (gate, clock, _) = Gate(Options(o => o.WorkspaceBytes = 100));
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            held.Add((await Bytes(gate, $"w{i}", Ws(W), 20)).Reservation!);
        }

        var x = gate.AcquireAsync(new AdmissionRequest(Pool, "x", Ws(X), 20), Ct).AsTask();
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await x).Outcome);
        held.ForEach(static r => r.Dispose());
    }

    // ---------- ADM-11, ADM-13, ADM-15, UF-3: bounded waits and queues ----------

    [Fact]
    public async Task ADM_11_a_waiter_times_out_and_is_removed()
    {
        var (gate, clock, _) = Gate();
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            held.Add((await Bytes(gate, $"p{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
        }

        var waiter = gate.AcquireAsync(new AdmissionRequest(Pool, "late", Ws(W), 10), Ct).AsTask();
        Assert.Equal(1, gate.Snapshot(Pool).ByteWaiters);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await waiter).Outcome);
        Assert.Equal(0, gate.Snapshot(Pool).ByteWaiters);
        held.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ADM_11_a_waiter_is_granted_when_capacity_returns()
    {
        var (gate, _, _) = Gate();
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            held.Add((await Bytes(gate, $"p{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
        }

        var waiter = gate.AcquireAsync(new AdmissionRequest(Pool, "late", Ws(W), 10), Ct).AsTask();
        held[0].Dispose();
        var (outcome, reservation) = await waiter;
        Assert.Equal(AdmissionOutcome.Granted, outcome);
        reservation!.Dispose();
        held.Skip(1).ToList().ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ADM_13_a_full_admission_queue_rejects_at_once()
    {
        var (gate, clock, probe) = Gate(Options(o => { o.AdmissionQueue = 3; o.WorkspaceWaiters = 1; }));
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            held.Add((await Bytes(gate, $"p{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
        }

        var waiters = Enumerable.Range(0, 3).Select(i => gate.AcquireAsync(new AdmissionRequest(Pool, $"q{i}", Ws(Guid.CreateVersion7()), 5), Ct).AsTask()).ToList();
        Assert.Equal(AdmissionOutcome.QueueFull, (await Bytes(gate, "q3", Ws(Guid.CreateVersion7()), 5)).Outcome);
        Assert.All(probe.Changes, s => Assert.True(s.ByteWaiters <= 3));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.All(await Task.WhenAll(waiters), static r => Assert.Equal(AdmissionOutcome.TimedOut, r.Outcome));
        held.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ADM_15_principal_and_workspace_waiter_caps_reject_with_429()
    {
        var (gate, clock, _) = Gate(Options(o => o.WorkspaceWaiters = 2));
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 5; i++)
        {
            held.Add((await Bytes(gate, $"p{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
        }

        var a1 = gate.AcquireAsync(new AdmissionRequest(Pool, "a", Ws(W), 5), Ct).AsTask();
        var a2 = gate.AcquireAsync(new AdmissionRequest(Pool, "a", Ws(W), 5), Ct).AsTask();
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "a", Ws(Guid.CreateVersion7()), 5)).Outcome); // third waiter of a
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "b", Ws(W), 5)).Outcome); // W's waiter cap (2)
        clock.Advance(TimeSpan.FromSeconds(2));
        await Task.WhenAll(a1, a2);
        held.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task UF_3_one_principal_cannot_hold_the_unattributed_queue()
    {
        var (gate, clock, _) = Gate(Options(o => o.UnattributedWaiters = 2));
        var held = new List<IAdmissionReservation> { (await Bytes(gate, "u1", U, 20)).Reservation!, (await Bytes(gate, "u2", U, 20)).Reservation! };
        var a = gate.AcquireAsync(new AdmissionRequest(Pool, "a", U, 5), Ct).AsTask();
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "a", U, 5)).Outcome); // A's one U waiter
        var b = gate.AcquireAsync(new AdmissionRequest(Pool, "b", U, 5), Ct).AsTask(); // B still finds a place
        Assert.Equal(AdmissionOutcome.QueueFull, (await Bytes(gate, "c", U, 5)).Outcome); // U waiter cap: 503
        clock.Advance(TimeSpan.FromSeconds(2));
        await Task.WhenAll(a, b);
        held.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    // ---------- ADM-5: grant and cancellation are atomic ----------

    [Fact]
    public async Task ADM_5_grant_and_cancellation_at_the_same_instant_leave_the_counters_balanced()
    {
        for (var round = 0; round < 200; round++)
        {
            var (gate, _, _) = Gate();
            var held = new List<IAdmissionReservation>();
            for (var i = 0; i < 5; i++)
            {
                held.Add((await Bytes(gate, $"p{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
            }

            using var cancel = new CancellationTokenSource();
            var waiter = gate.AcquireAsync(new AdmissionRequest(Pool, "late", Ws(W), 10), cancel.Token).AsTask();
            if (round % 2 == 0)
            {
                held[0].Dispose();
                await cancel.CancelAsync();
            }
            else
            {
                await cancel.CancelAsync();
                held[0].Dispose();
            }

            var (_, reservation) = await waiter;
            reservation?.Dispose();
            held.Skip(1).ToList().ForEach(static r => r.Dispose());
            AssertQuiescent(gate);
        }
    }

    // ---------- GROW-429, ADM-6: growth never waits and never barges ----------

    [Fact]
    public async Task GROW_growth_is_own_cap_429_or_shared_503()
    {
        var (gate, _, _) = Gate();
        var a = (await Bytes(gate, "a", Ws(W), 15)).Reservation!;
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, a.TryGrow(6)); // own P_cap 20: 429
        Assert.Equal(AdmissionOutcome.Granted, a.TryGrow(5));
        Assert.Equal(20, a.Bytes);
        var d = (await Bytes(gate, "d", Ws(X), 10)).Reservation!;
        var fill = new List<IAdmissionReservation>();
        for (var i = 0; i < 3; i++)
        {
            fill.Add((await Bytes(gate, $"f{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
        }

        fill.Add((await Bytes(gate, "e", Ws(Guid.CreateVersion7()), 10)).Reservation!); // M is full (100)
        Assert.Equal(AdmissionOutcome.Insufficient, d.TryGrow(5)); // shared capacity: 503
        a.Dispose(); // growth is released with its reservation
        Assert.Equal(80, gate.Snapshot(Pool).Bytes);
        d.Dispose();
        fill.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task GROW_growth_fails_while_a_waiter_is_queued_even_if_the_bytes_fit()
    {
        var (gate, clock, _) = Gate();
        var a = (await Bytes(gate, "a", Ws(W), 10)).Reservation!;
        var fill = new List<IAdmissionReservation>();
        for (var i = 0; i < 4; i++)
        {
            fill.Add((await Bytes(gate, $"f{i}", Ws(Guid.CreateVersion7()), 20)).Reservation!);
        }

        // 10 bytes free; a waiter for 15 queues; a growth of 5 would fit but must not pass it.
        var waiter = gate.AcquireAsync(new AdmissionRequest(Pool, "w", Ws(Guid.CreateVersion7()), 15), Ct).AsTask();
        Assert.Equal(AdmissionOutcome.Insufficient, a.TryGrow(5));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await waiter).Outcome);
        Assert.Equal(AdmissionOutcome.Granted, a.TryGrow(5));
        a.Dispose();
        fill.ForEach(static r => r.Dispose());
        AssertQuiescent(gate);
    }

    // ---------- review findings (2026-12-14): growth and the large-reservation count; growth racing release ----------

    [Fact]
    public async Task GROW_F3_a_reservation_grown_past_the_large_threshold_counts_as_large()
    {
        // Code review M-2 (§21.4 rule 4, F-3): at most 2 concurrent reservations above the threshold, including grown ones.
        var (gate, _, _) = Gate(Options(static o =>
        {
            o.BudgetBytes = 1000;
            o.LargestReservationBytes = 200;
            o.PrincipalBytes = 200;
            o.PrincipalUnattributedBytes = 200;
            o.WorkspaceBytes = 400;
            o.UnattributedBytes = 400;
            o.LargeReservationThresholdBytes = 10;
        }));
        var held = new List<IAdmissionReservation>();
        for (var i = 0; i < 3; i++)
        {
            held.Add((await Bytes(gate, "a", Ws(W), 5)).Reservation!); // small: not large
        }

        Assert.Equal(AdmissionOutcome.Granted, held[0].TryGrow(20));
        Assert.Equal(AdmissionOutcome.Granted, held[1].TryGrow(20));
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, held[2].TryGrow(20)); // a third large one: 429
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Bytes(gate, "a", Ws(W), 20)).Outcome); // and no new large one
        Assert.Equal(AdmissionOutcome.Granted, held[2].TryGrow(5)); // still at the threshold: not large
        held[0].Dispose(); // a grown large reservation returns its large count with its bytes
        Assert.Equal(AdmissionOutcome.Granted, held[2].TryGrow(20));
        held[1].Dispose();
        held[2].Dispose();
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task GROW_growth_racing_release_never_leaks_bytes()
    {
        // Security review MN-1 (SR-m1 "exactly once"): a growth that races the reservation's release is either released with
        // it or refused; the pool always returns to empty.
        var (gate, _, _) = Gate(Options(static o =>
        {
            o.BudgetBytes = 1_000_000;
            o.LargestReservationBytes = 100_000;
            o.PrincipalBytes = 100_000;
            o.PrincipalUnattributedBytes = 100_000;
            o.WorkspaceBytes = 400_000;
            o.UnattributedBytes = 400_000;
        }));
        for (var i = 0; i < 2_000; i++)
        {
            var r = (await Bytes(gate, "a", Ws(W), 10)).Reservation!;
            using var go = new ManualResetEventSlim();
            var grow = Task.Run(() =>
            {
                go.Wait(Ct);
                for (var g = 0; g < 4; g++)
                {
                    try
                    {
                        r.TryGrow(1);
                    }
                    catch (ObjectDisposedException)
                    {
                        // released first: refused
                    }
                }
            }, Ct);
            var release = Task.Run(() =>
            {
                go.Wait(Ct);
                r.Dispose();
            }, Ct);
            go.Set();
            await Task.WhenAll(grow, release);
            var s = gate.Snapshot(Pool);
            Assert.True(s.Bytes == 0 && s.PrincipalEntries == 0 && s.WorkspaceEntries == 0, $"iteration {i}: {s.Bytes} bytes left after release");
        }
    }
}
