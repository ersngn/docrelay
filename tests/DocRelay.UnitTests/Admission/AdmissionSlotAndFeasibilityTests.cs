using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Admission;

namespace DocRelay.UnitTests.Admission;

/// <summary>
/// Transaction slots (T02 design §21.5 B, §22.4.2; SLOT-P1, SLOT-P2, SLOT-W1, SLOT-W2, UF-2), the startup feasibility rules
/// (FEAS-T; §21.5 A, §22.10) and the accounting churn (ACC-1). The proposed counts: S 8, S_w 4, S_u 2, 2 slot holders plus
/// waiters per principal, 1 U slot per principal, metadata sub-cap 5 (2 per workspace, 2 for U, 1 per principal across
/// both categories).
/// </summary>
public sealed class AdmissionSlotAndFeasibilityTests
{
    private const string Pool = "templates";
    private static readonly AccountingKey U = AccountingKey.Unattributed;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccountingKey Ws(Guid id) => AccountingKey.Workspace(id);

    private static AdmissionPoolOptions Pool8(Action<AdmissionPoolOptions>? change = null)
    {
        var o = new AdmissionPoolOptions
        {
            BudgetBytes = 100, LargestReservationBytes = 20, PrincipalBytes = 20, PrincipalUnattributedBytes = 20, WorkspaceBytes = 40,
            UnattributedBytes = 40,
        };
        change?.Invoke(o);
        return o;
    }

    private static (ResourceAdmissionGate Gate, ManualTimeProvider Clock) Gate(AdmissionPoolOptions? pool = null)
    {
        var options = new AdmissionOptions();
        options.Pools[Pool] = pool ?? Pool8();
        var clock = new ManualTimeProvider();
        return (new ResourceAdmissionGate(Microsoft.Extensions.Options.Options.Create(options), clock), clock);
    }

    private static async Task<(AdmissionOutcome Outcome, IDisposable? Slot)> Slot(ResourceAdmissionGate gate, string principal, AccountingKey key, SlotKind kind) =>
        await gate.AcquireTransactionSlotAsync(Pool, principal, key, kind, Ct);

    private static Task<(AdmissionOutcome Outcome, IDisposable? Slot)> SlotLater(ResourceAdmissionGate gate, string principal, AccountingKey key, SlotKind kind) =>
        gate.AcquireTransactionSlotAsync(Pool, principal, key, kind, Ct).AsTask();

    private static void AssertQuiescent(ResourceAdmissionGate gate)
    {
        var s = gate.Snapshot(Pool);
        Assert.Equal((0, 0, 0, 0, 0), (s.Slots, s.MetadataSlots, s.SlotWaiters, s.PrincipalEntries, s.WorkspaceEntries));
    }

    [Fact]
    public async Task SLOT_P1_a_principal_holds_at_most_two_slots_plus_waiters()
    {
        var (gate, _) = Gate();
        var w = Guid.CreateVersion7();
        var a1 = await Slot(gate, "a", Ws(w), SlotKind.Dispatch);
        var a2 = await Slot(gate, "a", Ws(w), SlotKind.Dispatch);
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Slot(gate, "a", Ws(Guid.CreateVersion7()), SlotKind.Dispatch)).Outcome);
        var b = await Slot(gate, "b", Ws(w), SlotKind.Dispatch); // another principal of the same workspace still gets one
        Assert.Equal(AdmissionOutcome.Granted, b.Outcome);
        a1.Slot!.Dispose();
        a2.Slot!.Dispose();
        b.Slot!.Dispose();
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task SLOT_W1_one_workspace_cannot_hold_every_slot_through_many_principals()
    {
        var (gate, clock) = Gate();
        var w = Guid.CreateVersion7();
        var attempts = Enumerable.Range(0, 6).Select(i => SlotLater(gate, $"w{i}", Ws(w), SlotKind.Dispatch)).ToList();
        var u = Enumerable.Range(0, 3).Select(i => SlotLater(gate, $"u{i}", U, SlotKind.Dispatch)).ToList();
        var x = await Slot(gate, "x", Ws(Guid.CreateVersion7()), SlotKind.Dispatch);
        var xMeta = await Slot(gate, "x2", Ws(Guid.CreateVersion7()), SlotKind.Metadata);
        Assert.Equal((AdmissionOutcome.Granted, AdmissionOutcome.Granted), (x.Outcome, xMeta.Outcome));
        var snapshot = gate.Snapshot(Pool);
        Assert.True(snapshot.WorkspaceSlots[w] <= 4 && snapshot.Slots - snapshot.WorkspaceSlots[w] - 2 >= 1);
        x.Slot!.Dispose();
        xMeta.Slot!.Dispose();
        clock.Advance(TimeSpan.FromSeconds(2));
        foreach (var r in await Task.WhenAll(attempts.Concat(u)))
        {
            r.Slot?.Dispose();
        }

        AssertQuiescent(gate);
    }

    [Fact]
    public async Task SLOT_W1_negative_control_without_the_workspace_slot_cap_the_workspace_holds_all_slots()
    {
        var (gate, clock) = Gate(Pool8(o => o.WorkspaceSlots = 8));
        var w = Guid.CreateVersion7();
        var held = new List<IDisposable>();
        for (var i = 0; i < 8; i++)
        {
            held.Add((await Slot(gate, $"w{i}", Ws(w), SlotKind.Dispatch)).Slot!);
        }

        var x = SlotLater(gate, "x", Ws(Guid.CreateVersion7()), SlotKind.Dispatch);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await x).Outcome);
        held.ForEach(static h => h.Dispose());
    }

    [Fact]
    public async Task SLOT_W2_one_principal_holds_at_most_one_metadata_slot_across_categories()
    {
        var (gate, clock) = Gate();
        var w = Guid.CreateVersion7();
        var a1 = await Slot(gate, "a", Ws(w), SlotKind.Metadata);
        Assert.Equal(AdmissionOutcome.Granted, a1.Outcome);
        var a2 = SlotLater(gate, "a", U, SlotKind.Metadata); // switching category gives no second metadata slot: it waits
        Assert.False(a2.IsCompleted);
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Slot(gate, "a", Ws(w), SlotKind.Metadata)).Outcome); // third: 429
        var b = await Slot(gate, "b", Ws(w), SlotKind.Metadata); // another principal of W gets W's second metadata slot
        Assert.Equal(AdmissionOutcome.Granted, b.Outcome);
        Assert.Equal(1, gate.Snapshot(Pool).PrincipalMetadataSlots["a"]);
        a1.Slot!.Dispose(); // A's own slot released: its waiter is granted
        var granted = await a2;
        Assert.Equal(AdmissionOutcome.Granted, granted.Outcome);
        granted.Slot!.Dispose();
        b.Slot!.Dispose();
        clock.Advance(TimeSpan.FromSeconds(2));
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task SLOT_W2_negative_control_with_two_metadata_slots_per_principal_another_member_is_starved()
    {
        var (gate, clock) = Gate(Pool8(o => o.PrincipalMetadataSlots = 2));
        var w = Guid.CreateVersion7();
        var a1 = await Slot(gate, "a", Ws(w), SlotKind.Metadata);
        var a2 = await Slot(gate, "a", Ws(w), SlotKind.Metadata);
        var b = SlotLater(gate, "b", Ws(w), SlotKind.Metadata);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AdmissionOutcome.TimedOut, (await b).Outcome);
        a1.Slot!.Dispose();
        a2.Slot!.Dispose();
    }

    [Fact]
    public async Task UF_2_a_principal_holds_one_U_slot_its_second_request_waits_its_third_is_429()
    {
        var (gate, clock) = Gate();
        var a1 = await Slot(gate, "a", U, SlotKind.Dispatch);
        var a2 = SlotLater(gate, "a", U, SlotKind.Metadata); // waits holding nothing
        Assert.False(a2.IsCompleted);
        Assert.Equal(AdmissionOutcome.RejectedOwnCap, (await Slot(gate, "a", U, SlotKind.Dispatch)).Outcome);
        var b = await Slot(gate, "b", U, SlotKind.Dispatch); // B still gets a U slot (S_u 2)
        Assert.Equal(AdmissionOutcome.Granted, b.Outcome);
        a1.Slot!.Dispose();
        var granted = await a2;
        Assert.Equal(AdmissionOutcome.Granted, granted.Outcome);
        granted.Slot!.Dispose();
        b.Slot!.Dispose();
        clock.Advance(TimeSpan.FromSeconds(2));
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task SLOT_P2_metadata_sub_cap_and_queue_discipline()
    {
        var (gate, clock) = Gate(Pool8(o => { o.MetadataWaiters = 3; o.WorkspaceMetadataWaiters = 1; o.UnattributedMetadataWaiters = 1; o.UnattributedSlotWaiters = 2; }));
        var held = new List<IDisposable>();
        for (var i = 0; i < 2; i++)
        {
            var w = Guid.CreateVersion7();
            held.Add((await Slot(gate, $"m{i}a", Ws(w), SlotKind.Metadata)).Slot!);
            held.Add((await Slot(gate, $"m{i}b", Ws(w), SlotKind.Metadata)).Slot!);
        }

        held.Add((await Slot(gate, "u1", U, SlotKind.Metadata)).Slot!);
        Assert.Equal(5, gate.Snapshot(Pool).MetadataSlots); // the sub-cap
        var blockedMeta = SlotLater(gate, "m9", Ws(Guid.CreateVersion7()), SlotKind.Metadata); // head of the queue, blocked by the sub-cap
        var dispatch = await Slot(gate, "d", Ws(Guid.CreateVersion7()), SlotKind.Dispatch); // not behind the blocked head
        Assert.Equal(AdmissionOutcome.Granted, dispatch.Outcome);
        var more = new[] { SlotLater(gate, "m8", Ws(Guid.CreateVersion7()), SlotKind.Metadata), SlotLater(gate, "m7", Ws(Guid.CreateVersion7()), SlotKind.Metadata) };
        Assert.Equal(AdmissionOutcome.QueueFull, (await Slot(gate, "m6", Ws(Guid.CreateVersion7()), SlotKind.Metadata)).Outcome); // metadata waiters full
        dispatch.Slot!.Dispose();
        clock.Advance(TimeSpan.FromSeconds(2));
        foreach (var r in await Task.WhenAll(more.Append(blockedMeta)))
        {
            r.Slot?.Dispose();
        }

        held.ForEach(static h => h.Dispose());
        AssertQuiescent(gate);
    }

    [Fact]
    public async Task ACC_1_churn_returns_every_counter_and_map_to_zero()
    {
        var (gate, clock) = Gate();
        var random = new Random(20261214);
        var principals = Enumerable.Range(0, 40).Select(static i => $"p{i}").ToArray();
        var workspaces = Enumerable.Range(0, 7).Select(static _ => Guid.CreateVersion7()).ToArray();
        var held = new List<IDisposable>();
        var pending = new List<Task>();
        for (var step = 0; step < 3000; step++)
        {
            var principal = principals[random.Next(principals.Length)];
            var key = random.Next(4) == 0 ? U : Ws(workspaces[random.Next(workspaces.Length)]);
            switch (random.Next(6))
            {
                case 0 or 1:
                    var bytes = gate.AcquireAsync(new AdmissionRequest(Pool, principal, key, random.Next(1, 21)), Ct).AsTask();
                    pending.Add(bytes.ContinueWith(t => { if (t.Result.Reservation is { } r) { lock (held) { held.Add(r); } } }, TaskScheduler.Default));
                    break;
                case 2 or 3:
                    var slot = gate.AcquireTransactionSlotAsync(Pool, principal, key, random.Next(2) == 0 ? SlotKind.Metadata : SlotKind.Dispatch, Ct).AsTask();
                    pending.Add(slot.ContinueWith(t => { if (t.Result.Slot is { } s) { lock (held) { held.Add(s); } } }, TaskScheduler.Default));
                    break;
                case 4:
                    IDisposable? release = null;
                    lock (held)
                    {
                        if (held.Count > 0)
                        {
                            var index = random.Next(held.Count);
                            release = held[index];
                            held.RemoveAt(index);
                        }
                    }

                    release?.Dispose();
                    release?.Dispose(); // forced double release
                    break;
                default:
                    clock.Advance(TimeSpan.FromMilliseconds(random.Next(0, 2500)));
                    break;
            }

            var s = gate.Snapshot(Pool);
            Assert.True(s.Bytes <= 100 && s.UnattributedBytes <= 40 && s.Slots <= 8 && s.MetadataSlots <= 5 && s.ByteWaiters <= 32 && s.SlotWaiters <= 32);
            Assert.All(s.WorkspaceBytes.Values, static v => Assert.True(v <= 40));
            Assert.All(s.PrincipalBytes.Values, static v => Assert.True(v <= 20));
            Assert.All(s.PrincipalSlotHoldersAndWaiters.Values, static v => Assert.True(v <= 2));
            Assert.All(s.PrincipalMetadataSlots.Values, static v => Assert.True(v <= 1));
            Assert.All(s.WorkspaceSlots.Values, static v => Assert.True(v <= 4));
        }

        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.WhenAll(pending);
        lock (held)
        {
            held.ForEach(static h => h.Dispose());
        }

        var final = gate.Snapshot(Pool);
        Assert.Equal((0L, 0, 0, 0, 0, 0), (final.Bytes, final.Slots, final.ByteWaiters, final.SlotWaiters, final.PrincipalEntries, final.WorkspaceEntries));
    }

    // ---------- FEAS-T ----------

    private static AdmissionOptions Feasible()
    {
        var options = new AdmissionOptions { BaselineHeapBytes = 100, HeadroomShare = 0.25 };
        options.Pools[Pool] = Pool8();
        return options;
    }

    [Fact]
    public void FEAS_T_the_proposed_configuration_is_feasible()
    {
        Assert.True(new AdmissionOptionsValidator(static () => 1000).Validate(null, Feasible()).Succeeded);
    }

    [Theory]
    [InlineData("FEAS-1", nameof(AdmissionPoolOptions.PrincipalUnattributedBytes), 10)] // R_top 20 > P_u 10: maximal fallback write never admitted
    [InlineData("FEAS-2", nameof(AdmissionPoolOptions.WorkspaceBytes), 30)]
    [InlineData("FEAS-7", nameof(AdmissionPoolOptions.UnattributedBytes), 60)]
    [InlineData("FEAS-8", nameof(AdmissionPoolOptions.UnattributedBytes), 30)]
    [InlineData("FEAS-C1", nameof(AdmissionPoolOptions.UnattributedSlots), 1)]
    [InlineData("FEAS-C1", nameof(AdmissionPoolOptions.WorkspaceSlots), 2)]
    [InlineData("FEAS-C2", nameof(AdmissionPoolOptions.PrincipalMetadataSlots), 2)] // N-1
    [InlineData("FEAS-C2", nameof(AdmissionPoolOptions.UnattributedMetadataSlots), 1)]
    [InlineData("FEAS-C2", nameof(AdmissionPoolOptions.MetadataSlots), 4)]
    [InlineData("FEAS-C3", nameof(AdmissionPoolOptions.WorkspaceWaiters), 2)]
    [InlineData("FEAS-C3", nameof(AdmissionPoolOptions.MetadataWaiters), 14)] // 8 + 6 + 1 > 14
    [InlineData("FEAS-C3", nameof(AdmissionPoolOptions.WorkspaceMetadataWaiters), 1)]
    public void FEAS_T_each_violated_condition_refuses_the_configuration(string rule, string property, long value)
    {
        var options = Feasible();
        var pool = options.Pools[Pool];
        var p = typeof(AdmissionPoolOptions).GetProperty(property)!;
        p.SetValue(pool, p.PropertyType == typeof(int) ? (object)(int)value : value);
        var result = new AdmissionOptionsValidator(static () => 1000).Validate(null, options);
        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains(rule, StringComparison.Ordinal));
    }

    [Fact]
    public void FEAS_T_heap_and_lookup_conditions_refuse_the_configuration()
    {
        Assert.Contains(new AdmissionOptionsValidator(static () => 200).Validate(null, Feasible()).Failures!, f => f.Contains("FEAS-4", StringComparison.Ordinal));
        var lane = Feasible();
        lane.Lookup.LaneRunning = 0;
        Assert.Contains(new AdmissionOptionsValidator(static () => 1000).Validate(null, lane).Failures!, f => f.Contains("FEAS-C4", StringComparison.Ordinal));
        var joiners = Feasible();
        joiners.Lookup.MaxJoiners = 271;
        Assert.Contains(new AdmissionOptionsValidator(static () => 1000).Validate(null, joiners).Failures!, f => f.Contains("J_max", StringComparison.Ordinal));
    }

    [Fact]
    public void FEAS_T_R_top_must_cover_the_largest_reservation_a_module_declares_for_the_pool()
    {
        // Code review M-1 (§21.5 A, §22.10 FEAS-1): the pool's R_top is checked against the routes' real maximum.
        var demand = new[] { new AdmissionPoolDemand(Pool, "Templates", 21) };
        var refused = new AdmissionOptionsValidator(demand, static () => 1000).Validate(null, Feasible());
        Assert.True(refused.Failed);
        Assert.Contains(refused.Failures!, f => f.Contains("FEAS-1", StringComparison.Ordinal) && f.Contains("Templates", StringComparison.Ordinal));
        Assert.True(new AdmissionOptionsValidator([new AdmissionPoolDemand(Pool, "Templates", 20)], static () => 1000).Validate(null, Feasible()).Succeeded);
        Assert.True(new AdmissionOptionsValidator([new AdmissionPoolDemand("unconfigured", "Other", 1_000_000)], static () => 1000).Validate(null, Feasible()).Succeeded);
    }
}
