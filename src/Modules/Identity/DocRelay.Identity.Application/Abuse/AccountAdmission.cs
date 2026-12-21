using System.Diagnostics.Metrics;
using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Abuse;

/// <summary>
/// The independent admission buckets (I04-SEC-01 §12 G-1, I04-SEC-02 §2.1): anonymous callers never take an account's
/// slots, and ordinary account operations never take its revocation capacity (nor the reverse).
/// </summary>
public enum AdmissionBucket
{
    /// <summary>Authenticated and post-authentication operations that lock the account row, and the last-seen refresh.</summary>
    Account,

    /// <summary>Sign-out and the revocation of one's own valid session (I04-SEC-02).</summary>
    Revocation,

    /// <summary>The anonymous email-verification paths that lock a pending account's row (verify-email, reissue).</summary>
    Verification,
}

/// <summary>The closed set of admitted operations; each belongs to exactly one bucket (I04-SEC-02 §2.1, review m4).</summary>
public enum AdmissionOperation
{
    SignIn,
    VerifySignInMfa,
    StepUp,
    BeginMfaSetup,
    ConfirmMfa,
    DisableMfa,
    Refresh,
    SignOut,
    RevokeSession,
    VerifyEmail,
    Reissue,
}

/// <summary>
/// Per-key, per-process admission in front of the operations that wait on an account's rows (I04-SEC-01 §5, §12;
/// I04-SEC-02): at most <see cref="PerKeyLimit"/> admitted operations per (bucket, key), so one account holds at most that
/// many connections of this process's control pool per bucket while it waits on its own rows. A further request is refused
/// at once (no queue, no timer, no I/O) and counted on <see cref="RefusalsInstrument"/> with only the operation and bucket
/// as tags — never an account, email, address, session or token. Bookkeeping is one entry per key with an admitted lease,
/// removed when its count returns to zero. The gate only decides whether an operation starts: database locking and
/// transactions are unchanged.
/// <para>Callers hold the lease in a <c>using</c> around the whole transaction-executor call, so it is released after the
/// connection has returned to the pool, on success, refusal outcomes, exceptions and cancellation alike.</para>
/// </summary>
public sealed class AccountAdmission
{
    /// <summary>Approved by the owner (2026-12-21): two operations per account per process, per bucket.</summary>
    public const int PerKeyLimit = 2;

    /// <summary>The module's meter (the first in the codebase; naming per BACKEND_ENGINEERING_STANDARDS §13).</summary>
    public const string MeterName = "DocRelay.Identity";

    /// <summary>Admission refusals, tagged <c>operation</c> and <c>bucket</c> from closed sets (11 series).</summary>
    public const string RefusalsInstrument = "docrelay.identity.admission.refusals";

    /// <summary>The <c>Retry-After</c> of a refusal.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>The canonical refusal (429 <c>RATE_LIMITED</c>); endpoints add <c>Retry-After</c> by reference identity.</summary>
    public static readonly Error Refused = new(ErrorCodes.RateLimited);

    private readonly Dictionary<(AdmissionBucket, Guid), int> _inFlight = [];
    private readonly Lock _gate = new();
    private readonly Counter<long> _refusals;

    public AccountAdmission(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _refusals = meters.Create(MeterName).CreateCounter<long>(RefusalsInstrument, "{refusal}",
            "Admission refusals of account operations, by operation and bucket (no identifiers).");
    }

    /// <summary>The bucket an operation belongs to; an undefined value throws.</summary>
    public static AdmissionBucket BucketOf(AdmissionOperation operation) => operation switch
    {
        AdmissionOperation.SignIn or AdmissionOperation.VerifySignInMfa or AdmissionOperation.StepUp or AdmissionOperation.BeginMfaSetup
            or AdmissionOperation.ConfirmMfa or AdmissionOperation.DisableMfa or AdmissionOperation.Refresh => AdmissionBucket.Account,
        AdmissionOperation.SignOut or AdmissionOperation.RevokeSession => AdmissionBucket.Revocation,
        AdmissionOperation.VerifyEmail or AdmissionOperation.Reissue => AdmissionBucket.Verification,
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    /// <summary>A lease to dispose exactly when the operation has ended, or null (refused and counted) at the key's limit.</summary>
    public IDisposable? TryEnter(AdmissionOperation operation, Guid key)
    {
        var bucket = BucketOf(operation);
        var operationTag = OperationTag(operation);
        bool refused;
        lock (_gate)
        {
            var count = _inFlight.GetValueOrDefault((bucket, key));
            refused = count >= PerKeyLimit;
            if (!refused)
            {
                _inFlight[(bucket, key)] = count + 1;
            }
        }

        if (refused)
        {
            // Outside the gate's lock; only closed-set tags, never the key.
            _refusals.Add(1, new KeyValuePair<string, object?>("operation", operationTag),
                new KeyValuePair<string, object?>("bucket", BucketTag(bucket)));
            return null;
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

    private static string OperationTag(AdmissionOperation operation) => operation switch
    {
        AdmissionOperation.SignIn => "sign_in",
        AdmissionOperation.VerifySignInMfa => "verify_sign_in_mfa",
        AdmissionOperation.StepUp => "step_up",
        AdmissionOperation.BeginMfaSetup => "begin_mfa_setup",
        AdmissionOperation.ConfirmMfa => "confirm_mfa",
        AdmissionOperation.DisableMfa => "disable_mfa",
        AdmissionOperation.Refresh => "refresh",
        AdmissionOperation.SignOut => "sign_out",
        AdmissionOperation.RevokeSession => "revoke_session",
        AdmissionOperation.VerifyEmail => "verify_email",
        AdmissionOperation.Reissue => "reissue",
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static string BucketTag(AdmissionBucket bucket) => bucket switch
    {
        AdmissionBucket.Account => "account",
        AdmissionBucket.Revocation => "revocation",
        AdmissionBucket.Verification => "verification",
        _ => throw new ArgumentOutOfRangeException(nameof(bucket)),
    };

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
