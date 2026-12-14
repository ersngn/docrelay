namespace DocRelay.BuildingBlocks.Application.Admission;

/// <summary>
/// The accounting key of an admitted resource (T02 design §22.4): a verified workspace, or the single process-wide
/// unattributed category U (unknown, failed or timed-out lookups and verified non-members). Fixed when the resource is
/// acquired; never changed (no promotion).
/// </summary>
public readonly record struct AccountingKey(Guid? VerifiedWorkspace)
{
    public static AccountingKey Unattributed { get; } = new(null);

    public static AccountingKey Workspace(Guid workspaceId) =>
        workspaceId == Guid.Empty ? throw new ArgumentException("A verified workspace id is required.", nameof(workspaceId)) : new(workspaceId);

    public bool IsUnattributed => VerifiedWorkspace is null;

    public override string ToString() => IsUnattributed ? "U" : "workspace";
}

/// <summary>
/// The largest reservation a module's gated routes can take from a pool (design §21.5 A, §22.10: R_top is the largest
/// legitimate reservation of any gated route). Modules register one per pool they use; startup feasibility requires the
/// pool's R_top to cover it (FEAS-1), so a configuration in which a maximal legitimate request could never be admitted
/// does not start.
/// </summary>
public sealed record AdmissionPoolDemand(string Pool, string Module, long LargestReservationBytes);

/// <summary>A byte reservation request (design §10.8): the pool, the authenticated principal's digest, its key and the bytes.</summary>
public readonly record struct AdmissionRequest(string Pool, string PrincipalKey, AccountingKey Key, long Bytes);

/// <summary>Outcomes, mapped by OD-T02-2 (design §22.6): own limits → 429; shared capacity → 503; a gone client → no response.</summary>
public enum AdmissionOutcome
{
    Granted,

    /// <summary>The caller's own principal limit (across categories, or its share inside U) or its own verified workspace's cap: 429.</summary>
    RejectedOwnCap,

    /// <summary>A bounded queue is full: 503 immediately.</summary>
    QueueFull,

    /// <summary>A growth that does not fit M, U_cap, or would pass a queued waiter: 503 (growth only).</summary>
    Insufficient,

    /// <summary>The bounded wait expired: 503.</summary>
    TimedOut,

    /// <summary>The request was aborted while waiting: no response.</summary>
    Cancelled,
}

/// <summary>Transaction-slot kinds (design §21.5 B): pre-admission metadata and size queries, or everything else.</summary>
public enum SlotKind
{
    Metadata,
    Dispatch,
}

/// <summary>
/// A granted byte reservation. Released exactly once by <see cref="IDisposable.Dispose"/> (idempotent). Growth never waits
/// (VBM, design §21.4.3): granted, own cap (429), or insufficient shared capacity (503).
/// </summary>
public interface IAdmissionReservation : IDisposable
{
    long Bytes { get; }

    AccountingKey Key { get; }

    AdmissionOutcome TryGrow(long additionalBytes);
}

/// <summary>The process-local admission gate (design §10.8, §21.5, §22; OD-T02-16). One implementation, in BuildingBlocks.Infrastructure.</summary>
public interface IResourceAdmission
{
    /// <summary>False when the pool has no configuration: its routes fail closed (503).</summary>
    bool IsConfigured(string pool);

    ValueTask<(AdmissionOutcome Outcome, IAdmissionReservation? Reservation)> AcquireAsync(
        AdmissionRequest request, CancellationToken cancellationToken);

    ValueTask<(AdmissionOutcome Outcome, IDisposable? Slot)> AcquireTransactionSlotAsync(
        string pool, string principalKey, AccountingKey key, SlotKind kind, CancellationToken cancellationToken);
}

/// <summary>Request-scoped holder set by the endpoint that acquired the reservation; handlers only grow it (design §10.8).</summary>
public interface IAdmissionContext
{
    IAdmissionReservation? Current { get; set; }
}

/// <summary>The default request-scoped <see cref="IAdmissionContext"/>.</summary>
public sealed class AdmissionContext : IAdmissionContext
{
    public IAdmissionReservation? Current { get; set; }
}

/// <summary>The preliminary lookup's answer (OD-T02-17): accounting only, never authorization.</summary>
public enum MembershipLookupResult
{
    Member,
    NotMember,
    Failed,
}

/// <summary>
/// The coalescing preliminary membership lookup (design §22.5). <paramref name="lookup"/> runs at most once per in-flight
/// (principal, target workspace) identity, in its own DI scope, launched from a waiting caller's own request context, with
/// its own timeout; the caller waits at most the request-side bound. The answer chooses only the accounting key.
/// </summary>
public interface IMembershipLookupCoalescer
{
    ValueTask<AccountingKey> ResolveAsync(
        string principalKey, Guid targetWorkspace, Func<IServiceProvider, CancellationToken, Task<MembershipLookupResult>> lookup,
        CancellationToken requestAborted);
}
