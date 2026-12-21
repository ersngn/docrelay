using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Abuse;

/// <summary>The independent admission buckets (I04-SEC-01 §12 G-1): anonymous callers never take an account's slots.</summary>
public enum AdmissionBucket
{
    /// <summary>Authenticated and post-authentication operations that lock the account row or write its session rows.</summary>
    Account,

    /// <summary>The anonymous email-verification paths that lock a pending account's row (verify-email, reissue).</summary>
    Verification,
}

/// <summary>
/// Per-key, per-process admission in front of the operations that wait on an account's rows (I04-SEC-01 §5, §12): at most
/// <see cref="PerKeyLimit"/> admitted operations per (bucket, key), so one account can hold at most that many connections of
/// this process's control pool while it waits on its own rows. A further request is refused at once (no queue, no timer,
/// no I/O). Bookkeeping is one entry per key with an admitted lease, removed when its count returns to zero. The gate only
/// decides whether an operation starts: database locking and transactions are unchanged.
/// <para>Callers hold the lease in a <c>using</c> around the whole transaction-executor call, so it is released after the
/// connection has returned to the pool, on success, refusal outcomes, exceptions and cancellation alike.</para>
/// </summary>
public sealed class AccountAdmission
{
    /// <summary>Approved by the owner (2026-12-21, decision 4): two operations per account per process, per bucket.</summary>
    public const int PerKeyLimit = 2;

    /// <summary>The <c>Retry-After</c> of a refusal.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>The canonical refusal (429 <c>RATE_LIMITED</c>); endpoints add <c>Retry-After</c> by reference identity.</summary>
    public static readonly Error Refused = new(ErrorCodes.RateLimited);

    private readonly Dictionary<(AdmissionBucket, Guid), int> _inFlight = [];
    private readonly Lock _gate = new();

    /// <summary>A lease to dispose exactly when the operation has ended, or null when the key's limit is reached.</summary>
    public IDisposable? TryEnter(AdmissionBucket bucket, Guid key)
    {
        lock (_gate)
        {
            var count = _inFlight.GetValueOrDefault((bucket, key));
            if (count >= PerKeyLimit)
            {
                return null;
            }

            _inFlight[(bucket, key)] = count + 1;
        }

        return new Lease(this, bucket, key);
    }

    /// <summary>The admitted operations of one key (tests and diagnostics).</summary>
    public int InFlight(AdmissionBucket bucket, Guid key)
    {
        lock (_gate)
        {
            return _inFlight.GetValueOrDefault((bucket, key));
        }
    }

    /// <summary>The number of keys with an admitted lease (tests: the bookkeeping is bounded and emptied).</summary>
    public int Entries
    {
        get
        {
            lock (_gate)
            {
                return _inFlight.Count;
            }
        }
    }

    private void Release(AdmissionBucket bucket, Guid key)
    {
        lock (_gate)
        {
            var count = _inFlight.GetValueOrDefault((bucket, key));
            if (count <= 1)
            {
                _inFlight.Remove((bucket, key));
            }
            else
            {
                _inFlight[(bucket, key)] = count - 1;
            }
        }
    }

    private sealed class Lease(AccountAdmission owner, AdmissionBucket bucket, Guid key) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(bucket, key);
            }
        }
    }
}
