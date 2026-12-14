using DocRelay.BuildingBlocks.Application.Admission;
using Microsoft.Extensions.Options;

namespace DocRelay.BuildingBlocks.Infrastructure.Admission;

/// <summary>
/// A consistent view of one pool, taken under the gate lock (test instrumentation and metrics; never identifiers in logs).
/// </summary>
public sealed record AdmissionPoolSnapshot(
    long Bytes, long UnattributedBytes, IReadOnlyDictionary<Guid, long> WorkspaceBytes, IReadOnlyDictionary<string, long> PrincipalBytes,
    IReadOnlyDictionary<string, long> PrincipalUnattributedBytes, int Slots, int UnattributedSlots, int MetadataSlots,
    int UnattributedMetadataSlots, IReadOnlyDictionary<Guid, int> WorkspaceSlots, IReadOnlyDictionary<Guid, int> WorkspaceMetadataSlots,
    IReadOnlyDictionary<string, int> PrincipalSlotHoldersAndWaiters, IReadOnlyDictionary<string, int> PrincipalMetadataSlots,
    int ByteWaiters, int SlotWaiters, int PrincipalEntries, int WorkspaceEntries);

/// <summary>Optional instrumentation: called under the gate lock after every state change (tests assert invariants here).</summary>
public interface IAdmissionGateObserver
{
    void Changed(string pool, AdmissionPoolSnapshot snapshot);
}

/// <summary>
/// The process-local admission gate (T02 design §10.3, §10.8, §21.4.5, §21.5 B, §22.4; OD-T02-16). One lock per pool protects
/// every counter and both queues, so a grant and a cancellation are atomic. Byte reservations and transaction slots are
/// charged to the principal and to an <see cref="AccountingKey"/> (a verified workspace or U), fixed at acquisition and
/// released exactly once against exactly those counters. Map entries are removed when their counters reach zero.
/// <list type="bullet">
/// <item>Own limits (the principal's across categories, its shares inside U, its own verified workspace's caps) reject
/// immediately with <see cref="AdmissionOutcome.RejectedOwnCap"/> (429). A request blocked only by its own slot holding may
/// wait as its one waiter of that kind.</item>
/// <item>Shared capacity (M, U_cap, slot caps) makes a request wait, FIFO among admissible waiters (a blocked waiter is
/// skipped, never head-of-line), for the bounded wait; expiry is <see cref="AdmissionOutcome.TimedOut"/> (503); a full
/// queue is <see cref="AdmissionOutcome.QueueFull"/> (503) at once.</item>
/// <item>Growth never waits and never passes a queued waiter (VBM, design §21.4.3).</item>
/// </list>
/// </summary>
public sealed class ResourceAdmissionGate : IResourceAdmission
{
    private readonly Dictionary<string, Pool> _pools;

    public ResourceAdmissionGate(IOptions<AdmissionOptions> options, TimeProvider clock, IAdmissionGateObserver? observer = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        _pools = options.Value.Pools.ToDictionary(static p => p.Key, p => new Pool(p.Key, p.Value, clock, observer), StringComparer.Ordinal);
    }

    public AdmissionPoolSnapshot Snapshot(string pool) => PoolOf(pool).Snapshot();

    public bool IsConfigured(string pool) => _pools.ContainsKey(pool);

    public ValueTask<(AdmissionOutcome Outcome, IAdmissionReservation? Reservation)> AcquireAsync(
        AdmissionRequest request, CancellationToken cancellationToken) =>
        PoolOf(request.Pool).AcquireBytesAsync(request, cancellationToken);

    public ValueTask<(AdmissionOutcome Outcome, IDisposable? Slot)> AcquireTransactionSlotAsync(
        string pool, string principalKey, AccountingKey key, SlotKind kind, CancellationToken cancellationToken) =>
        PoolOf(pool).AcquireSlotAsync(principalKey, key, kind, cancellationToken);

    private Pool PoolOf(string pool) =>
        _pools.TryGetValue(pool, out var p) ? p : throw new InvalidOperationException($"Admission pool '{pool}' is not configured.");

    private enum WaitState
    {
        Queued,
        Granted,
        Abandoned,
    }

    private sealed class PrincipalState
    {
        public long Bytes;
        public long UnattributedBytes;
        public int Large;
        public int ByteWaiters;
        public int UnattributedByteWaiters;
        public int SlotHolders;
        public int SlotWaiters;
        public int UnattributedSlots;
        public int UnattributedSlotWaiters;
        public int MetadataSlots;
        public int MetadataWaiters;

        public bool IsIdle => Bytes == 0 && UnattributedBytes == 0 && Large == 0 && ByteWaiters == 0 && UnattributedByteWaiters == 0
            && SlotHolders == 0 && SlotWaiters == 0 && UnattributedSlots == 0 && UnattributedSlotWaiters == 0 && MetadataSlots == 0
            && MetadataWaiters == 0;
    }

    private sealed class KeyState
    {
        public long Bytes;
        public int ByteWaiters;
        public int Slots;
        public int SlotWaiters;
        public int MetadataSlots;
        public int MetadataWaiters;

        public bool IsIdle => Bytes == 0 && ByteWaiters == 0 && Slots == 0 && SlotWaiters == 0 && MetadataSlots == 0 && MetadataWaiters == 0;
    }

    private sealed class ByteWaiter(AdmissionRequest request)
    {
        public AdmissionRequest Request { get; } = request;

        public TaskCompletionSource<AdmissionOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WaitState State { get; set; }
    }

    private sealed class SlotWaiter(string principal, AccountingKey key, SlotKind kind)
    {
        public string Principal { get; } = principal;

        public AccountingKey Key { get; } = key;

        public SlotKind Kind { get; } = kind;

        public TaskCompletionSource<AdmissionOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WaitState State { get; set; }
    }

    private sealed class Pool(string name, AdmissionPoolOptions o, TimeProvider clock, IAdmissionGateObserver? observer)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, PrincipalState> _principals = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, KeyState> _workspaces = [];
        private readonly KeyState _unattributed = new();
        private readonly LinkedList<ByteWaiter> _byteQueue = new();
        private readonly LinkedList<SlotWaiter> _slotQueue = new();
        private long _bytes;
        private int _slots;
        private int _metadataSlots;
        private int _metadataWaiters;

        public long LargeThreshold => o.LargeReservationThresholdBytes;

        public long Read(Reservation reservation)
        {
            lock (_lock)
            {
                return reservation.BytesLocked;
            }
        }

        public async ValueTask<(AdmissionOutcome, IAdmissionReservation?)> AcquireBytesAsync(AdmissionRequest request, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(request.PrincipalKey);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Bytes);
            ByteWaiter waiter;
            lock (_lock)
            {
                if (OwnByteCapBlocks(request.PrincipalKey, request.Key, request.Bytes))
                {
                    return (AdmissionOutcome.RejectedOwnCap, null);
                }

                // FIFO among admissible waiters: every release re-runs the grant pass, so no queued waiter is admissible at
                // rest, and a request that fits now is granted at once without waiting behind a blocked one.
                if (BytesFit(request.Key, request.Bytes))
                {
                    ChargeBytes(request.PrincipalKey, request.Key, request.Bytes, large: request.Bytes > o.LargeReservationThresholdBytes);
                    Notify();
                    return (AdmissionOutcome.Granted, new Reservation(this, request.PrincipalKey, request.Key, request.Bytes));
                }

                var principal = PrincipalOf(request.PrincipalKey);
                var key = KeyOf(request.Key);
                if (principal.ByteWaiters >= o.PrincipalWaiters
                    || (request.Key.IsUnattributed ? principal.UnattributedByteWaiters >= o.PrincipalUnattributedWaiters : key.ByteWaiters >= o.WorkspaceWaiters))
                {
                    Release(request.PrincipalKey, request.Key);
                    return (AdmissionOutcome.RejectedOwnCap, null);
                }

                if (_byteQueue.Count >= o.AdmissionQueue || (request.Key.IsUnattributed && key.ByteWaiters >= o.UnattributedWaiters))
                {
                    Release(request.PrincipalKey, request.Key);
                    return (AdmissionOutcome.QueueFull, null);
                }

                waiter = new ByteWaiter(request);
                principal.ByteWaiters++;
                if (request.Key.IsUnattributed)
                {
                    principal.UnattributedByteWaiters++;
                }

                key.ByteWaiters++;
                _byteQueue.AddLast(waiter);
                Notify();
            }

            AdmissionOutcome outcome;
            try
            {
                outcome = await waiter.Completion.Task.WaitAsync(o.BoundedWait, clock, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                outcome = ct.IsCancellationRequested ? AdmissionOutcome.Cancelled : AdmissionOutcome.TimedOut;
                lock (_lock)
                {
                    if (waiter.State == WaitState.Queued)
                    {
                        _byteQueue.Remove(waiter);
                        Unqueue(waiter);
                        waiter.State = WaitState.Abandoned;
                        GrantWaiters();
                        Notify();
                        return (outcome, null);
                    }
                }

                // Granted at the instant of expiry or cancellation (ADM-5): the grant is released at once.
                if (waiter.State == WaitState.Granted)
                {
                    new Reservation(this, request.PrincipalKey, request.Key, request.Bytes).Dispose();
                }

                return (outcome, null);
            }

            return outcome == AdmissionOutcome.Granted
                ? (outcome, new Reservation(this, request.PrincipalKey, request.Key, request.Bytes))
                : (outcome, null);
        }

        public async ValueTask<(AdmissionOutcome, IDisposable?)> AcquireSlotAsync(string principalKey, AccountingKey key, SlotKind kind, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(principalKey);
            SlotWaiter waiter;
            lock (_lock)
            {
                var principal = PrincipalOf(principalKey);
                var state = KeyOf(key);
                if (principal.SlotHolders + principal.SlotWaiters >= o.PrincipalSlots)
                {
                    Release(principalKey, key);
                    return (AdmissionOutcome.RejectedOwnCap, null);
                }

                if (SlotFits(principal, key, state, kind))
                {
                    ChargeSlot(principal, key, state, kind);
                    Notify();
                    return (AdmissionOutcome.Granted, new Slot(this, principalKey, key, kind));
                }

                // Own per-kind waiter bounds (one U waiter, one metadata waiter) and the own workspace's waiter caps: 429.
                if ((key.IsUnattributed && principal.UnattributedSlotWaiters >= o.PrincipalUnattributedSlotWaiters)
                    || (kind == SlotKind.Metadata && principal.MetadataWaiters >= o.PrincipalMetadataWaiters)
                    || (!key.IsUnattributed && (state.SlotWaiters >= o.WorkspaceSlotWaiters
                        || (kind == SlotKind.Metadata && state.MetadataWaiters >= o.WorkspaceMetadataWaiters))))
                {
                    Release(principalKey, key);
                    return (AdmissionOutcome.RejectedOwnCap, null);
                }

                if (_slotQueue.Count >= o.SlotQueue
                    || (kind == SlotKind.Metadata && _metadataWaiters >= o.MetadataWaiters)
                    || (key.IsUnattributed && (state.SlotWaiters >= o.UnattributedSlotWaiters
                        || (kind == SlotKind.Metadata && state.MetadataWaiters >= o.UnattributedMetadataWaiters))))
                {
                    Release(principalKey, key);
                    return (AdmissionOutcome.QueueFull, null);
                }

                waiter = new SlotWaiter(principalKey, key, kind);
                principal.SlotWaiters++;
                state.SlotWaiters++;
                if (key.IsUnattributed)
                {
                    principal.UnattributedSlotWaiters++;
                }

                if (kind == SlotKind.Metadata)
                {
                    principal.MetadataWaiters++;
                    state.MetadataWaiters++;
                    _metadataWaiters++;
                }

                _slotQueue.AddLast(waiter);
                Notify();
            }

            AdmissionOutcome outcome;
            try
            {
                outcome = await waiter.Completion.Task.WaitAsync(o.BoundedWait, clock, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                outcome = ct.IsCancellationRequested ? AdmissionOutcome.Cancelled : AdmissionOutcome.TimedOut;
                lock (_lock)
                {
                    if (waiter.State == WaitState.Queued)
                    {
                        _slotQueue.Remove(waiter);
                        UnqueueSlot(waiter);
                        waiter.State = WaitState.Abandoned;
                        GrantWaiters();
                        Notify();
                        return (outcome, null);
                    }
                }

                if (waiter.State == WaitState.Granted)
                {
                    new Slot(this, principalKey, key, kind).Dispose();
                }

                return (outcome, null);
            }

            return outcome == AdmissionOutcome.Granted ? (outcome, new Slot(this, principalKey, key, kind)) : (outcome, null);
        }

        /// <summary>
        /// Grows a live reservation (design §21.4): its state changes under the pool lock, so a growth racing the reservation's
        /// release is either refused or released with it (security review MN-1). A reservation that grows past the large
        /// threshold counts towards the principal's large reservations from then on (§21.4 rule 4, F-3; code review M-2).
        /// </summary>
        public AdmissionOutcome TryGrow(Reservation reservation, long additional)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(additional);
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(reservation.ReleasedLocked, reservation);
                var principalKey = reservation.PrincipalKey;
                var key = reservation.Key;
                var becomesLarge = !reservation.LargeLocked && reservation.BytesLocked + additional > o.LargeReservationThresholdBytes;
                if (OwnByteCapBlocks(principalKey, key, additional, growing: true)
                    || (becomesLarge && (_principals.TryGetValue(principalKey, out var p) ? p.Large : 0) >= o.PrincipalLargeReservations))
                {
                    return AdmissionOutcome.RejectedOwnCap;
                }

                if (_byteQueue.Count > 0 || !BytesFit(key, additional))
                {
                    return AdmissionOutcome.Insufficient; // never passes a queued waiter (no barging)
                }

                ChargeBytes(principalKey, key, additional, large: becomesLarge);
                reservation.BytesLocked += additional;
                reservation.LargeLocked |= becomesLarge;
                Notify();
                return AdmissionOutcome.Granted;
            }
        }

        /// <summary>Releases a reservation, including any growth, exactly once (SR-m1, ADM-4), under the pool lock.</summary>
        public void Release(Reservation reservation)
        {
            lock (_lock)
            {
                if (reservation.ReleasedLocked)
                {
                    return;
                }

                reservation.ReleasedLocked = true;
                ReleaseBytes(reservation.PrincipalKey, reservation.Key, reservation.BytesLocked, reservation.LargeLocked);
            }
        }

        /// <summary>Under the pool lock (the caller holds it).</summary>
        private void ReleaseBytes(string principalKey, AccountingKey key, long bytes, bool large)
        {
            _bytes -= bytes;
            var principal = _principals[principalKey];
            principal.Bytes -= bytes;
            if (large)
            {
                principal.Large--;
            }

            var state = KeyOf(key);
            state.Bytes -= bytes;
            if (key.IsUnattributed)
            {
                principal.UnattributedBytes -= bytes;
            }

            Release(principalKey, key);
            GrantWaiters();
            Notify();
        }

        public void ReleaseSlot(string principalKey, AccountingKey key, SlotKind kind)
        {
            lock (_lock)
            {
                var principal = _principals[principalKey];
                var state = KeyOf(key);
                _slots--;
                principal.SlotHolders--;
                state.Slots--;
                if (key.IsUnattributed)
                {
                    principal.UnattributedSlots--;
                }

                if (kind == SlotKind.Metadata)
                {
                    _metadataSlots--;
                    principal.MetadataSlots--;
                    state.MetadataSlots--;
                }

                Release(principalKey, key);
                GrantWaiters();
                Notify();
            }
        }

        public AdmissionPoolSnapshot Snapshot()
        {
            lock (_lock)
            {
                return SnapshotLocked();
            }
        }

        private AdmissionPoolSnapshot SnapshotLocked() => new(
            _bytes, _unattributed.Bytes, _workspaces.ToDictionary(static w => w.Key, static w => w.Value.Bytes),
            _principals.ToDictionary(static p => p.Key, static p => p.Value.Bytes, StringComparer.Ordinal),
            _principals.ToDictionary(static p => p.Key, static p => p.Value.UnattributedBytes, StringComparer.Ordinal),
            _slots, _unattributed.Slots, _metadataSlots, _unattributed.MetadataSlots,
            _workspaces.ToDictionary(static w => w.Key, static w => w.Value.Slots),
            _workspaces.ToDictionary(static w => w.Key, static w => w.Value.MetadataSlots),
            _principals.ToDictionary(static p => p.Key, static p => p.Value.SlotHolders + p.Value.SlotWaiters, StringComparer.Ordinal),
            _principals.ToDictionary(static p => p.Key, static p => p.Value.MetadataSlots, StringComparer.Ordinal),
            _byteQueue.Count, _slotQueue.Count, _principals.Count, _workspaces.Count);

        private void Notify() => observer?.Changed(name, SnapshotLocked());

        private bool OwnByteCapBlocks(string principalKey, AccountingKey key, long bytes, bool growing = false)
        {
            _principals.TryGetValue(principalKey, out var principal);
            var current = principal?.Bytes ?? 0;
            if (current + bytes > o.PrincipalBytes)
            {
                return true;
            }

            if (!growing && bytes > o.LargeReservationThresholdBytes && (principal?.Large ?? 0) >= o.PrincipalLargeReservations)
            {
                return true;
            }

            if (key.IsUnattributed)
            {
                return (principal?.UnattributedBytes ?? 0) + bytes > o.PrincipalUnattributedBytes;
            }

            return (_workspaces.TryGetValue(key.VerifiedWorkspace!.Value, out var ws) ? ws.Bytes : 0) + bytes > o.WorkspaceBytes;
        }

        private bool BytesFit(AccountingKey key, long bytes) =>
            _bytes + bytes <= o.BudgetBytes && (!key.IsUnattributed || _unattributed.Bytes + bytes <= o.UnattributedBytes);

        private bool SlotFits(PrincipalState principal, AccountingKey key, KeyState state, SlotKind kind)
        {
            if (_slots >= o.Slots || state.Slots >= (key.IsUnattributed ? o.UnattributedSlots : o.WorkspaceSlots))
            {
                return false;
            }

            if (key.IsUnattributed && principal.UnattributedSlots >= o.PrincipalUnattributedSlots)
            {
                return false;
            }

            return kind != SlotKind.Metadata
                || (_metadataSlots < o.MetadataSlots
                    && state.MetadataSlots < (key.IsUnattributed ? o.UnattributedMetadataSlots : o.WorkspaceMetadataSlots)
                    && principal.MetadataSlots < o.PrincipalMetadataSlots);
        }

        private void ChargeBytes(string principalKey, AccountingKey key, long bytes, bool large)
        {
            _bytes += bytes;
            var principal = PrincipalOf(principalKey);
            principal.Bytes += bytes;
            if (large)
            {
                principal.Large++;
            }

            KeyOf(key).Bytes += bytes;
            if (key.IsUnattributed)
            {
                principal.UnattributedBytes += bytes;
            }
        }

        private void ChargeSlot(PrincipalState principal, AccountingKey key, KeyState state, SlotKind kind)
        {
            _slots++;
            principal.SlotHolders++;
            state.Slots++;
            if (key.IsUnattributed)
            {
                principal.UnattributedSlots++;
            }

            if (kind == SlotKind.Metadata)
            {
                _metadataSlots++;
                principal.MetadataSlots++;
                state.MetadataSlots++;
            }
        }

        private void Unqueue(ByteWaiter waiter)
        {
            var principal = _principals[waiter.Request.PrincipalKey];
            principal.ByteWaiters--;
            if (waiter.Request.Key.IsUnattributed)
            {
                principal.UnattributedByteWaiters--;
            }

            KeyOf(waiter.Request.Key).ByteWaiters--;
            Release(waiter.Request.PrincipalKey, waiter.Request.Key);
        }

        private void UnqueueSlot(SlotWaiter waiter)
        {
            var principal = _principals[waiter.Principal];
            var state = KeyOf(waiter.Key);
            principal.SlotWaiters--;
            state.SlotWaiters--;
            if (waiter.Key.IsUnattributed)
            {
                principal.UnattributedSlotWaiters--;
            }

            if (waiter.Kind == SlotKind.Metadata)
            {
                principal.MetadataWaiters--;
                state.MetadataWaiters--;
                _metadataWaiters--;
            }

            Release(waiter.Principal, waiter.Key);
        }

        /// <summary>Grants every admissible waiter, FIFO; a waiter blocked by capacity is skipped; one whose own cap now blocks gets 429.</summary>
        private void GrantWaiters()
        {
            for (var node = _byteQueue.First; node is not null;)
            {
                var next = node.Next;
                var waiter = node.Value;
                var request = waiter.Request;
                if (OwnByteCapBlocks(request.PrincipalKey, request.Key, request.Bytes))
                {
                    _byteQueue.Remove(node);
                    Unqueue(waiter);
                    waiter.State = WaitState.Abandoned;
                    waiter.Completion.TrySetResult(AdmissionOutcome.RejectedOwnCap);
                }
                else if (BytesFit(request.Key, request.Bytes))
                {
                    _byteQueue.Remove(node);
                    Unqueue(waiter);
                    ChargeBytes(request.PrincipalKey, request.Key, request.Bytes, large: request.Bytes > o.LargeReservationThresholdBytes);
                    waiter.State = WaitState.Granted;
                    waiter.Completion.TrySetResult(AdmissionOutcome.Granted);
                }

                node = next;
            }

            for (var node = _slotQueue.First; node is not null;)
            {
                var next = node.Next;
                var waiter = node.Value;
                var principal = PrincipalOf(waiter.Principal);
                var state = KeyOf(waiter.Key);
                if (SlotFits(principal, waiter.Key, state, waiter.Kind))
                {
                    _slotQueue.Remove(node);
                    UnqueueSlot(waiter);
                    principal = PrincipalOf(waiter.Principal);
                    state = KeyOf(waiter.Key);
                    ChargeSlot(principal, waiter.Key, state, waiter.Kind);
                    waiter.State = WaitState.Granted;
                    waiter.Completion.TrySetResult(AdmissionOutcome.Granted);
                }

                node = next;
            }
        }

        private PrincipalState PrincipalOf(string principalKey)
        {
            if (!_principals.TryGetValue(principalKey, out var state))
            {
                state = new PrincipalState();
                _principals.Add(principalKey, state);
            }

            return state;
        }

        private KeyState KeyOf(AccountingKey key)
        {
            if (key.VerifiedWorkspace is not { } workspace)
            {
                return _unattributed;
            }

            if (!_workspaces.TryGetValue(workspace, out var state))
            {
                state = new KeyState();
                _workspaces.Add(workspace, state);
            }

            return state;
        }

        /// <summary>Removes the principal's and the workspace's map entries once every counter is zero (design §21.5 B).</summary>
        private void Release(string principalKey, AccountingKey key)
        {
            if (_principals.TryGetValue(principalKey, out var principal) && principal.IsIdle)
            {
                _principals.Remove(principalKey);
            }

            if (key.VerifiedWorkspace is { } workspace && _workspaces.TryGetValue(workspace, out var state) && state.IsIdle)
            {
                _workspaces.Remove(workspace);
            }
        }
    }

    /// <summary>A byte reservation. Its mutable state is read and written only under its pool's lock (the *Locked members).</summary>
    private sealed class Reservation(Pool pool, string principalKey, AccountingKey key, long bytes) : IAdmissionReservation
    {
        public string PrincipalKey => principalKey;

        public AccountingKey Key => key;

        public long BytesLocked { get; set; } = bytes;

        public bool LargeLocked { get; set; } = bytes > pool.LargeThreshold;

        public bool ReleasedLocked { get; set; }

        public long Bytes => pool.Read(this);

        public AdmissionOutcome TryGrow(long additionalBytes) => pool.TryGrow(this, additionalBytes);

        /// <summary>Releases the reservation, including any growth, exactly once (SR-m1, ADM-4).</summary>
        public void Dispose() => pool.Release(this);
    }

    private sealed class Slot(Pool pool, string principalKey, AccountingKey key, SlotKind kind) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                pool.ReleaseSlot(principalKey, key, kind);
            }
        }
    }
}
