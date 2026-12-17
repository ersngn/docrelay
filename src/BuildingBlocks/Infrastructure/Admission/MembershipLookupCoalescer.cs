using DocRelay.BuildingBlocks.Application.Admission;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocRelay.BuildingBlocks.Infrastructure.Admission;

/// <summary>Why a request was keyed to U without a member answer (metrics without identifiers; CAL-L).</summary>
public enum LookupFallbackReason
{
    PrincipalEntries,
    Lane,
    QueueFull,
    JoinerCap,
    Timeout,
    Failed,
    NotMember,
}

/// <summary>A consistent view of the lookup state, taken under its lock (tests and metrics).</summary>
public sealed record LookupSnapshot(
    int Entries, int Running, int Queued, int Joiners, IReadOnlyDictionary<Guid, int> LaneRunning, IReadOnlyDictionary<Guid, int> LaneQueued,
    IReadOnlyDictionary<string, int> PrincipalEntries, IReadOnlyDictionary<string, int> PrincipalJoiners, long UnderlyingQueries);

/// <summary>Application shutdown, supplied by the host (the lookup query's token is linked to it, never to a caller).</summary>
public interface IAdmissionShutdownSignal
{
    CancellationToken Stopping { get; }
}

/// <summary>
/// The coalescing preliminary membership lookup (T02 design §22.5; OD-T02-17, accounting only, never authorization).
/// <list type="bullet">
/// <item><b>Identity</b>: (authenticated principal digest, target workspace id). At most one underlying query per identity is
/// in flight; concurrent requests of the same identity join it. Different identities never share a result.</item>
/// <item><b>Bounds</b>: at most <see cref="LookupOptions.Permits"/> running entries; per claimed workspace id (lane) one
/// running and <see cref="LookupOptions.LaneQueued"/> queued entries; <see cref="LookupOptions.PrincipalEntries"/> entries
/// per principal; <see cref="LookupOptions.JoinersPerEntry"/> joiners per entry, <see cref="LookupOptions.PrincipalJoiners"/>
/// per principal and <see cref="LookupOptions.MaxJoiners"/> overall, the creator included. Any bound reached: immediate
/// fallback to U.</item>
/// <item><b>Lifecycle</b>: an entry owns its lane place, its principal entry and, while running, a permit, and releases them
/// exactly once when its query <b>ends</b> (T_lkp plus the provider's cancellation time), never when a caller stops
/// waiting. The query runs in its own DI scope with its own timeout, linked only to application shutdown, launched from a
/// waiting joiner's own request context (the access port derives the user from the request). A caller waits at most
/// <see cref="LookupOptions.RequestWait"/>; its cancellation releases only its own joiner handle. On completion the entry is
/// removed and its result is delivered to the attached joiners only: no completed result is ever reused.</item>
/// </list>
/// </summary>
public sealed class MembershipLookupCoalescer(
    IServiceScopeFactory scopes, IOptions<AdmissionOptions> options, TimeProvider clock, IAdmissionShutdownSignal? shutdown = null)
    : IMembershipLookupCoalescer
{
    private readonly LookupOptions _o = options?.Value.Lookup ?? throw new ArgumentNullException(nameof(options));
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Principal, Guid Workspace), Entry> _entries = [];
    private readonly LinkedList<Entry> _queue = new();
    private readonly Dictionary<Guid, int> _laneRunning = [];
    private readonly Dictionary<Guid, int> _laneQueued = [];
    private readonly Dictionary<string, int> _principalEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _principalJoiners = new(StringComparer.Ordinal);
    private readonly long[] _fallbacks = new long[Enum.GetValues<LookupFallbackReason>().Length];
    private int _running;
    private int _joiners;
    private long _underlyingQueries;

    private enum EntryState
    {
        Queued,
        Startable,
        Running,
    }

    public long FallbackCount(LookupFallbackReason reason) => Interlocked.Read(ref _fallbacks[(int)reason]);

    public LookupSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new LookupSnapshot(_entries.Count, _running, _queue.Count, _joiners, new Dictionary<Guid, int>(_laneRunning),
                new Dictionary<Guid, int>(_laneQueued), new Dictionary<string, int>(_principalEntries, StringComparer.Ordinal),
                new Dictionary<string, int>(_principalJoiners, StringComparer.Ordinal), Interlocked.Read(ref _underlyingQueries));
        }
    }

    public async ValueTask<AccountingKey> ResolveAsync(
        string principalKey, Guid targetWorkspace, Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> lookup,
        CancellationToken requestAborted)
    {
        ArgumentException.ThrowIfNullOrEmpty(principalKey);
        ArgumentNullException.ThrowIfNull(lookup);
        if (targetWorkspace == Guid.Empty)
        {
            return AccountingKey.Unattributed;
        }

        Handle handle;
        lock (_lock)
        {
            if (!TryJoinOrCreateLocked(principalKey, targetWorkspace, lookup, out handle, out var reason))
            {
                Fallback(reason);
                return AccountingKey.Unattributed;
            }
        }

        var entry = handle.Entry;
        using var wait = new CancellationTokenSource(_o.RequestWait, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, wait.Token);
        try
        {
            await entry.StartGate.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref entry.RunnerClaimed, 1, 0) == 0)
            {
                Launch(entry);
            }

            var result = await entry.Result.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            Detach(handle);
            if (result == MembershipLookupResult.Member)
            {
                return AccountingKey.Workspace(targetWorkspace);
            }

            Fallback(result == MembershipLookupResult.NotMember ? LookupFallbackReason.NotMember : LookupFallbackReason.Failed);
            return AccountingKey.Unattributed;
        }
        catch (OperationCanceledException)
        {
            Detach(handle);
            if (!requestAborted.IsCancellationRequested)
            {
                Fallback(LookupFallbackReason.Timeout);
            }

            return AccountingKey.Unattributed;
        }
    }

    private bool TryJoinOrCreateLocked(
        string principal, Guid workspace, Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> lookup, out Handle handle,
        out LookupFallbackReason reason)
    {
        handle = null!;
        var joiners = _principalJoiners.GetValueOrDefault(principal);
        if (_joiners >= _o.MaxJoiners || joiners >= _o.PrincipalJoiners)
        {
            reason = LookupFallbackReason.JoinerCap;
            return false;
        }

        if (_entries.TryGetValue((principal, workspace), out var existing))
        {
            if (existing.Joiners >= _o.JoinersPerEntry)
            {
                reason = LookupFallbackReason.JoinerCap;
                return false;
            }

            handle = AttachLocked(existing);
            reason = default;
            return true;
        }

        if (_principalEntries.GetValueOrDefault(principal) >= _o.PrincipalEntries)
        {
            reason = LookupFallbackReason.PrincipalEntries;
            return false;
        }

        var startable = _running < _o.Permits && _laneRunning.GetValueOrDefault(workspace) < _o.LaneRunning;
        if (!startable && _laneQueued.GetValueOrDefault(workspace) >= _o.LaneQueued)
        {
            reason = LookupFallbackReason.Lane;
            return false;
        }

        if (!startable && _queue.Count >= _o.Queue)
        {
            reason = LookupFallbackReason.QueueFull;
            return false;
        }

        var entry = new Entry(principal, workspace, lookup);
        _entries.Add((principal, workspace), entry);
        Increment(_principalEntries, principal);
        if (startable)
        {
            MakeStartableLocked(entry);
        }
        else
        {
            entry.Node = _queue.AddLast(entry);
            Increment(_laneQueued, workspace);
        }

        handle = AttachLocked(entry);
        reason = default;
        return true;
    }

    private Handle AttachLocked(Entry entry)
    {
        var handle = new Handle(entry);
        entry.Handles.Add(handle);
        entry.Joiners++;
        _joiners++;
        Increment(_principalJoiners, entry.Principal);
        return handle;
    }

    private void MakeStartableLocked(Entry entry)
    {
        entry.State = EntryState.Startable;
        _running++;
        Increment(_laneRunning, entry.Workspace);
        entry.StartGate.TrySetResult();
    }

    /// <summary>Starts the underlying query once, from the claiming joiner's own execution context, in its own DI scope.</summary>
    private void Launch(Entry entry)
    {
        lock (_lock)
        {
            if (entry.State != EntryState.Startable || !ReferenceEquals(_entries.GetValueOrDefault((entry.Principal, entry.Workspace)), entry))
            {
                return; // abandoned by the last joiner before this claim (its permit was already released)
            }

            entry.State = EntryState.Running;
        }

        Interlocked.Increment(ref _underlyingQueries);
        _ = Task.Run(async () =>
        {
            var result = MembershipLookupResult.Failed;
            try
            {
                using var timeout = new CancellationTokenSource(_o.QueryTimeout, clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, shutdown?.Stopping ?? CancellationToken.None);
                await using var scope = scopes.CreateAsyncScope();
                result = await entry.Lookup(scope.ServiceProvider, linked.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a failed preliminary lookup is only an accounting fallback (OD-T02-17), never a response
            catch (Exception)
#pragma warning restore CA1031
            {
                result = MembershipLookupResult.Failed;
            }
            finally
            {
                Complete(entry, result);
            }
        });
    }

    private void Complete(Entry entry, MembershipLookupResult result)
    {
        lock (_lock)
        {
            _entries.Remove((entry.Principal, entry.Workspace));
            _running--;
            Decrement(_laneRunning, entry.Workspace);
            Decrement(_principalEntries, entry.Principal);
            foreach (var handle in entry.Handles)
            {
                ReleaseHandleLocked(handle);
            }

            StartNextLocked();
        }

        entry.Result.TrySetResult(result);
    }

    private void Detach(Handle handle)
    {
        lock (_lock)
        {
            if (!ReleaseHandleLocked(handle))
            {
                return;
            }

            var entry = handle.Entry;
            if (entry.Joiners > 0 || !ReferenceEquals(_entries.GetValueOrDefault((entry.Principal, entry.Workspace)), entry))
            {
                return;
            }

            if (entry.State == EntryState.Queued)
            {
                _queue.Remove(entry.Node!);
                Decrement(_laneQueued, entry.Workspace);
                _entries.Remove((entry.Principal, entry.Workspace));
                Decrement(_principalEntries, entry.Principal);
            }
            else if (entry.State == EntryState.Startable && Interlocked.CompareExchange(ref entry.RunnerClaimed, 1, 0) == 0)
            {
                // Granted a permit but never started, and nobody waits: release without running (no wasted query).
                _entries.Remove((entry.Principal, entry.Workspace));
                _running--;
                Decrement(_laneRunning, entry.Workspace);
                Decrement(_principalEntries, entry.Principal);
                entry.Result.TrySetResult(MembershipLookupResult.Failed);
                StartNextLocked();
            }

            // A running entry keeps its capacity until its query ends (Complete).
        }
    }

    /// <summary>Releases one joiner handle exactly once (per-handle flag); false if it was already released.</summary>
    private bool ReleaseHandleLocked(Handle handle)
    {
        if (handle.Released)
        {
            return false;
        }

        handle.Released = true;
        handle.Entry.Joiners--;
        _joiners--;
        Decrement(_principalJoiners, handle.Entry.Principal);
        return true;
    }

    private void StartNextLocked()
    {
        for (var node = _queue.First; node is not null && _running < _o.Permits;)
        {
            var next = node.Next;
            var entry = node.Value;
            if (_laneRunning.GetValueOrDefault(entry.Workspace) < _o.LaneRunning)
            {
                _queue.Remove(node);
                entry.Node = null;
                Decrement(_laneQueued, entry.Workspace);
                MakeStartableLocked(entry);
            }

            node = next;
        }
    }

    private void Fallback(LookupFallbackReason reason) => Interlocked.Increment(ref _fallbacks[(int)reason]);

    private static void Increment<TKey>(Dictionary<TKey, int> map, TKey key)
        where TKey : notnull => map[key] = map.GetValueOrDefault(key) + 1;

    private static void Decrement<TKey>(Dictionary<TKey, int> map, TKey key)
        where TKey : notnull
    {
        var value = map[key] - 1;
        if (value == 0)
        {
            map.Remove(key);
        }
        else
        {
            map[key] = value;
        }
    }

    private sealed class Entry(string principal, Guid workspace, Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> lookup)
    {
        public int RunnerClaimed;

        public string Principal { get; } = principal;

        public Guid Workspace { get; } = workspace;

        public Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> Lookup { get; } = lookup;

        public EntryState State { get; set; }

        public int Joiners { get; set; }

        public List<Handle> Handles { get; } = [];

        public LinkedListNode<Entry>? Node { get; set; }

        public TaskCompletionSource StartGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<MembershipLookupResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Handle(Entry entry)
    {
        public Entry Entry { get; } = entry;

        public bool Released { get; set; }
    }
}
