using DocRelay.Spikes.StorageRemote.Configuration;

namespace DocRelay.Spikes.StorageRemote.Budget;

/// <summary>S3 request classes as billed (resource budget §1). LIST is billed with PUT; DELETE is free but counted.</summary>
public enum RequestClass
{
    Unknown,
    PutClass,
    GetClass,
    ListClass,
    DeleteClass,

    /// <summary>A control-plane read (STS, SSO, IAM, KMS metadata, tagging, Access Analyzer, S3 Control). Counted
    /// against <see cref="RequestBudget.MaxControlPlaneRequests"/>; KMS API calls also add to the KMS estimate.</summary>
    ControlPlane,
}

/// <summary>The worst-case cost of ONE provider request attempt. The SDK is configured with no internal retries
/// (MaxErrorRetry = 0), so each attempt — including harness retries and browser requests — reserves separately.
/// <paramref name="EstimatedKmsRequests"/> is a conservative upper bound of implicit KMS calls on SSE-KMS
/// buckets (for example 1 for a PUT or GET, 2 for a copy); it is an estimate, never an observed count.</summary>
public sealed record OperationCost(
    RequestClass Class,
    long UploadBytes,
    long MaxDownloadBytes,
    long NewStoredObjects,
    long NewStoredBytes,
    long EstimatedKmsRequests);

public enum BudgetDenial
{
    None,
    UnknownRequestClass,
    InvalidCost,
    StopActive,
    RunDurationExceeded,
    PutClassExhausted,
    GetClassExhausted,
    StoredObjectsExhausted,
    StoredBytesExhausted,
    DownloadBytesExhausted,
    KmsEstimateExhausted,
    ProbeCapacityExhausted,
    Overflow,
    ControlPlaneExhausted,

    /// <summary>The write-ahead journal could not durably record the reservation: nothing is sent (fail closed).</summary>
    JournalUnavailable,
}

/// <summary>Write-ahead record of every reservation (CR-RTH-03). <see cref="Reserved"/> runs BEFORE the counters
/// change and before the request is dispatched; if it throws, the request is refused. Used for operator
/// reconciliation after a crash, never to resume a run.</summary>
public interface IBudgetJournal
{
    void Reserved(long sequence, OperationCost cost, bool isStopProbe);

    void Adjusted(long sequence, string kind, long storedObjects, long storedBytes, long downloadRefund);
}

public sealed record BudgetSnapshot(
    long PutClass, long GetClass, long StoredObjects, long StoredBytes, long UploadedBytes, long DownloadedBytes,
    long EstimatedKms, long ProbeObjects, long Attempts, bool Stopped, long ControlPlane = 0);

/// <summary>
/// Run-wide budget (H-11). Every limit is enforced BEFORE the next request: a request is sent only after a
/// successful <see cref="TryReserve"/>.
/// <list type="bullet">
/// <item>Requests and uploaded bytes are charged at reservation (they are sent even if refused).</item>
/// <item>Stored objects and bytes stay charged unless the provider definitively reports that nothing was stored
/// (<see cref="Reservation.ReleaseStorage"/>). Download bytes are reserved at their maximum and settled to the
/// actual amount.</item>
/// <item>Capacity for the approved stop probes (one PUT, one 16-byte object and one KMS estimate each) is held back
/// from ordinary operations, and probes keep a short grace period after the deadline.</item>
/// <item>The deadline is the EARLIER of start + MaxRunMinutes and the manifest window end minus a cleanup reserve.</item>
/// <item>There is no resume: a run attempt starts at zero exactly once (the run store refuses a second attempt
/// with the same run identity), and every reservation is journaled before dispatch.</item>
/// <item>Any exhaustion is reported through <see cref="Exhausted"/> so the run can stop.</item>
/// </list>
/// These limits are not an AWS billing cap.
/// </summary>
public sealed class RequestBudget
{
    public const long ProbePayloadBytes = 16;

    /// <summary>Internal safety bound on control-plane requests per run. It is tighter than anything the resource
    /// budget requires (control-plane reads are free except KMS API requests, which also count as KMS) and is
    /// not configurable.</summary>
    public const long MaxControlPlaneRequests = 5_000;
    public static readonly TimeSpan CleanupReserve = TimeSpan.FromHours(4);
    public static readonly TimeSpan ProbeGrace = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private readonly RunLimits _limits;
    private readonly IClock _clock;
    private long _put;
    private long _get;
    private long _storedObjects;
    private long _storedBytes;
    private long _uploaded;
    private long _downloaded;
    private long _kms;
    private long _probeObjects;
    private long _attempts;
    private long _controlPlane;
    private bool _stopped;
    private readonly IBudgetJournal? _journal;

    public RequestBudget(RunLimits limits, IClock clock, DateTimeOffset? windowNotAfter = null, IBudgetJournal? journal = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.Violations(RunLimits.ApprovedPhase1Maxima).Count > 0)
        {
            throw new ArgumentException("limits exceed the approved Phase 1 maxima", nameof(limits));
        }

        _limits = limits;
        _clock = clock;
        var byDuration = clock.UtcNow.AddMinutes(limits.MaxRunMinutes);
        Deadline = windowNotAfter is { } end && end - CleanupReserve < byDuration ? end - CleanupReserve : byDuration;
        _journal = journal;
    }

    public DateTimeOffset Deadline { get; }

    /// <summary>Raised (outside the lock) when a reservation is refused because a limit or the deadline is
    /// exhausted. The harness stops the run on it.</summary>
    public event Action<BudgetDenial>? Exhausted;

    public BudgetSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new(_put, _get, _storedObjects, _storedBytes, _uploaded, _downloaded, _kms, _probeObjects, _attempts, _stopped, _controlPlane);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
        }
    }

    public (Reservation? Reservation, BudgetDenial Denial) TryReserve(OperationCost cost, bool isStopProbe = false)
    {
        var result = Reserve(cost, isStopProbe);
        if (result.Denial is not (BudgetDenial.None or BudgetDenial.StopActive or BudgetDenial.UnknownRequestClass or BudgetDenial.InvalidCost))
        {
            Exhausted?.Invoke(result.Denial);
        }

        return result;
    }

    private (Reservation? Reservation, BudgetDenial Denial) Reserve(OperationCost cost, bool isStopProbe)
    {
        ArgumentNullException.ThrowIfNull(cost);
        if (cost.Class == RequestClass.Unknown)
        {
            return (null, BudgetDenial.UnknownRequestClass);
        }

        if (cost.UploadBytes < 0 || cost.MaxDownloadBytes < 0 || cost.NewStoredObjects < 0 || cost.NewStoredBytes < 0
            || cost.EstimatedKmsRequests < 0)
        {
            return (null, BudgetDenial.InvalidCost);
        }

        lock (_gate)
        {
            if (_stopped && !isStopProbe)
            {
                return (null, BudgetDenial.StopActive);
            }

            var now = _clock.UtcNow;
            if (now >= (isStopProbe ? Deadline + ProbeGrace : Deadline))
            {
                return (null, BudgetDenial.RunDurationExceeded);
            }

            try
            {
                checked
                {
                    var probesLeft = isStopProbe ? 0 : _limits.MaxProbeObjects - _probeObjects;
                    var putAfter = _put + (cost.Class is RequestClass.PutClass or RequestClass.ListClass ? 1 : 0);
                    var getAfter = _get + (cost.Class == RequestClass.GetClass ? 1 : 0);
                    var objectsAfter = _storedObjects + cost.NewStoredObjects;
                    var bytesAfter = _storedBytes + cost.NewStoredBytes;
                    var downAfter = _downloaded + cost.MaxDownloadBytes;
                    var kmsAfter = _kms + cost.EstimatedKmsRequests;
                    var uploadedAfter = _uploaded + cost.UploadBytes;
                    var controlAfter = _controlPlane + (cost.Class == RequestClass.ControlPlane ? 1 : 0);
                    if (controlAfter > MaxControlPlaneRequests)
                    {
                        return (null, BudgetDenial.ControlPlaneExhausted);
                    }

                    if (isStopProbe && (_probeObjects + cost.NewStoredObjects > _limits.MaxProbeObjects || cost.NewStoredObjects > 1))
                    {
                        return (null, BudgetDenial.ProbeCapacityExhausted);
                    }

                    if (putAfter > _limits.MaxPutClassRequests - probesLeft)
                    {
                        return (null, BudgetDenial.PutClassExhausted);
                    }

                    if (getAfter > _limits.MaxGetClassRequests)
                    {
                        return (null, BudgetDenial.GetClassExhausted);
                    }

                    if (objectsAfter > _limits.MaxStoredObjects - probesLeft)
                    {
                        return (null, BudgetDenial.StoredObjectsExhausted);
                    }

                    if (bytesAfter > _limits.MaxStoredBytes - (probesLeft * ProbePayloadBytes))
                    {
                        return (null, BudgetDenial.StoredBytesExhausted);
                    }

                    if (downAfter > _limits.MaxDownloadedBytes)
                    {
                        return (null, BudgetDenial.DownloadBytesExhausted);
                    }

                    if (kmsAfter > _limits.MaxEstimatedKmsRequests - probesLeft)
                    {
                        return (null, BudgetDenial.KmsEstimateExhausted);
                    }

                    var attemptsAfter = _attempts + 1;
                    var probesAfter = _probeObjects + (isStopProbe ? cost.NewStoredObjects : 0);
                    try
                    {
                        _journal?.Reserved(attemptsAfter, cost, isStopProbe);
                    }
#pragma warning disable CA1031 // Any journal failure must refuse the request (fail closed).
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        return (null, BudgetDenial.JournalUnavailable);
                    }

                    _put = putAfter;
                    _get = getAfter;
                    _storedObjects = objectsAfter;
                    _storedBytes = bytesAfter;
                    _downloaded = downAfter;
                    _kms = kmsAfter;
                    _uploaded = uploadedAfter;
                    _attempts = attemptsAfter;
                    _probeObjects = probesAfter;
                    _controlPlane = controlAfter;
                }
            }
            catch (OverflowException)
            {
                return (null, BudgetDenial.Overflow);
            }

            return (new Reservation(this, cost, _attempts, isStopProbe), BudgetDenial.None);
        }
    }

    private void Adjust(long sequence, string kind, long storedObjects, long storedBytes, long downloadRefund)
    {
        lock (_gate)
        {
            // Never below zero: a refund can only return what this reservation charged.
            _storedObjects = Math.Max(0, _storedObjects - storedObjects);
            _storedBytes = Math.Max(0, _storedBytes - storedBytes);
            _downloaded = Math.Max(0, _downloaded - downloadRefund);
            TryJournalAdjustment(sequence, kind, storedObjects, storedBytes, downloadRefund);
        }
    }

    /// <summary>Full refund of a reservation whose request was provably never dispatched (refused at the final
    /// dispatch boundary). The journal keeps both the reservation and the refund.</summary>
    private void Unreserve(long sequence, OperationCost cost, bool isStopProbe)
    {
        lock (_gate)
        {
            _put = Math.Max(0, _put - (cost.Class is RequestClass.PutClass or RequestClass.ListClass ? 1 : 0));
            _get = Math.Max(0, _get - (cost.Class == RequestClass.GetClass ? 1 : 0));
            _storedObjects = Math.Max(0, _storedObjects - cost.NewStoredObjects);
            _storedBytes = Math.Max(0, _storedBytes - cost.NewStoredBytes);
            _downloaded = Math.Max(0, _downloaded - cost.MaxDownloadBytes);
            _kms = Math.Max(0, _kms - cost.EstimatedKmsRequests);
            _uploaded = Math.Max(0, _uploaded - cost.UploadBytes);
            _probeObjects = Math.Max(0, _probeObjects - (isStopProbe ? cost.NewStoredObjects : 0));
            _controlPlane = Math.Max(0, _controlPlane - (cost.Class == RequestClass.ControlPlane ? 1 : 0));
            TryJournalAdjustment(sequence, "not-dispatched", cost.NewStoredObjects, cost.NewStoredBytes, cost.MaxDownloadBytes);
        }
    }

    private void TryJournalAdjustment(long sequence, string kind, long storedObjects, long storedBytes, long downloadRefund)
    {
        try
        {
            _journal?.Adjusted(sequence, kind, storedObjects, storedBytes, downloadRefund);
        }
#pragma warning disable CA1031 // A lost adjustment only overstates usage (conservative); it never blocks.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>An outstanding reservation. Without a call the conservative charges stay.</summary>
    public sealed class Reservation
    {
        private readonly RequestBudget _owner;
        private readonly OperationCost _cost;
        private readonly long _sequence;
        private readonly bool _isStopProbe;
        private int _storageReleased;
        private int _downloadSettled;
        private int _cancelled;

        internal Reservation(RequestBudget owner, OperationCost cost, long sequence, bool isStopProbe)
        {
            _owner = owner;
            _cost = cost;
            _sequence = sequence;
            _isStopProbe = isStopProbe;
        }

        /// <summary>Call ONLY when the request was provably never handed to the transport (the final dispatch
        /// check refused it). Refunds the whole reservation once; excludes any later release or settlement.</summary>
        public void CancelUndispatched()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0 && Volatile.Read(ref _storageReleased) == 0 && Volatile.Read(ref _downloadSettled) == 0)
            {
                Interlocked.Exchange(ref _storageReleased, 1);
                Interlocked.Exchange(ref _downloadSettled, 1);
                _owner.Unreserve(_sequence, _cost, _isStopProbe);
            }
        }

        /// <summary>Call only when the provider definitively reports that no object version was stored: a 400 or
        /// 403 refusal. Never for 5xx, transport errors or other ambiguous outcomes.</summary>
        public void ReleaseStorage()
        {
            if (Interlocked.Exchange(ref _storageReleased, 1) == 0)
            {
                _owner.Adjust(_sequence, "storage-released", _cost.NewStoredObjects, _cost.NewStoredBytes, 0);
            }
        }

        public void SettleDownload(long actualBytes)
        {
            if (actualBytes < 0 || actualBytes > _cost.MaxDownloadBytes || Interlocked.Exchange(ref _downloadSettled, 1) != 0)
            {
                return;
            }

            _owner.Adjust(_sequence, "download-settled", 0, 0, _cost.MaxDownloadBytes - actualBytes);
        }
    }
}
