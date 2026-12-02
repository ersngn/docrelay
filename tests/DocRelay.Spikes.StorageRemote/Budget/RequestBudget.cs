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
}

public sealed record BudgetSnapshot(
    long PutClass, long GetClass, long StoredObjects, long StoredBytes, long UploadedBytes, long DownloadedBytes,
    long EstimatedKms, long ProbeObjects, long Attempts, bool Stopped);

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
/// <item>Counters can be seeded from a prior snapshot of the same run (a re-invocation never starts at zero).</item>
/// <item>Any exhaustion is reported through <see cref="Exhausted"/> so the run can stop.</item>
/// </list>
/// These limits are not an AWS billing cap.
/// </summary>
public sealed class RequestBudget
{
    public const long ProbePayloadBytes = 16;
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
    private bool _stopped;

    public RequestBudget(RunLimits limits, IClock clock, DateTimeOffset? windowNotAfter = null, BudgetSnapshot? prior = null)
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
        if (prior is not null)
        {
            _put = prior.PutClass;
            _get = prior.GetClass;
            _storedObjects = prior.StoredObjects;
            _storedBytes = prior.StoredBytes;
            _uploaded = prior.UploadedBytes;
            _downloaded = prior.DownloadedBytes;
            _kms = prior.EstimatedKms;
            _probeObjects = prior.ProbeObjects;
            _attempts = prior.Attempts;
        }
    }

    public DateTimeOffset Deadline { get; }

    /// <summary>Raised (outside the lock) when a reservation is refused because a limit or the deadline is
    /// exhausted. The harness stops the run on it.</summary>
    public event Action<BudgetDenial>? Exhausted;

    public BudgetSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new(_put, _get, _storedObjects, _storedBytes, _uploaded, _downloaded, _kms, _probeObjects, _attempts, _stopped);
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

                    _put = putAfter;
                    _get = getAfter;
                    _storedObjects = objectsAfter;
                    _storedBytes = bytesAfter;
                    _downloaded = downAfter;
                    _kms = kmsAfter;
                    _uploaded = uploadedAfter;
                    _attempts = attemptsAfter;
                    _probeObjects = probesAfter;
                }
            }
            catch (OverflowException)
            {
                return (null, BudgetDenial.Overflow);
            }

            return (new Reservation(this, cost), BudgetDenial.None);
        }
    }

    private void Adjust(long storedObjects, long storedBytes, long downloadRefund)
    {
        lock (_gate)
        {
            _storedObjects -= storedObjects;
            _storedBytes -= storedBytes;
            _downloaded -= downloadRefund;
        }
    }

    /// <summary>An outstanding reservation. Without a call the conservative charges stay.</summary>
    public sealed class Reservation
    {
        private readonly RequestBudget _owner;
        private readonly OperationCost _cost;
        private int _storageReleased;
        private int _downloadSettled;

        internal Reservation(RequestBudget owner, OperationCost cost)
        {
            _owner = owner;
            _cost = cost;
        }

        /// <summary>Call only when the provider definitively reports that no object version was stored: a 400 or
        /// 403 refusal. Never for 5xx, transport errors or other ambiguous outcomes.</summary>
        public void ReleaseStorage()
        {
            if (Interlocked.Exchange(ref _storageReleased, 1) == 0)
            {
                _owner.Adjust(_cost.NewStoredObjects, _cost.NewStoredBytes, 0);
            }
        }

        public void SettleDownload(long actualBytes)
        {
            if (actualBytes < 0 || actualBytes > _cost.MaxDownloadBytes || Interlocked.Exchange(ref _downloadSettled, 1) != 0)
            {
                return;
            }

            _owner.Adjust(0, 0, _cost.MaxDownloadBytes - actualBytes);
        }
    }
}
