using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Results;

namespace DocRelay.Spikes.StorageRemote.Stop;

/// <summary>
/// H-14 stop mode. On a stop request the harness schedules no further contract work, cancels in-flight work,
/// refuses new grants and new non-probe requests, and keeps its in-memory probe grants only for verification.
/// It never calls AWS policy-management operations: attaching <c>drtest-stop</c>, the stop SCP, revoking access,
/// stopping compute and cleanup stay with the human operator (runbook §6.5).
/// </summary>
public sealed class StopController(RequestBudget budget)
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _dispatch = new();
    private int _stopped;
    private int _inFlight;

    public bool IsStopped => Volatile.Read(ref _stopped) == 1;

    /// <summary>Why the run stopped (operator request, budget exhaustion, deadline). Safe text only.</summary>
    public string? Reason { get; private set; }

    /// <summary>Cancelled when stop is requested; in-flight contract operations observe it.</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>Normal requests already dispatched when the stop took effect (CR-RTH-04). They may have reached
    /// AWS and may still complete there: a transmitted request cannot always be cancelled.</summary>
    public int InFlightAtStop { get; private set; }

    /// <summary>Normal requests currently between the final dispatch check and their completion.</summary>
    public int InFlight
    {
        get
        {
            lock (_dispatch)
            {
                return _inFlight;
            }
        }
    }

    public void RequestStop(string reason = "operator stop")
    {
        lock (_dispatch)
        {
            if (_stopped == 1)
            {
                return;
            }

            Reason = reason;
            InFlightAtStop = _inFlight;
            Volatile.Write(ref _stopped, 1);
        }

        budget.Stop();
        _cts.Cancel();
    }

    /// <summary>The final request-dispatch boundary (CR-RTH-04): atomically checks the stop and registers the
    /// request as in flight, so a stop can never slip between the check and the send. Returns null after a stop.
    /// The authorized stop probe does not use this gate (it has its own reserved budget path).</summary>
    public DispatchTicket? TryBeginDispatch()
    {
        lock (_dispatch)
        {
            if (_stopped == 1)
            {
                return null;
            }

            _inFlight++;
            return new DispatchTicket(this);
        }
    }

    private void EndDispatch()
    {
        lock (_dispatch)
        {
            _inFlight--;
        }
    }

    public sealed class DispatchTicket : IDisposable
    {
        private StopController? _owner;

        internal DispatchTicket(StopController owner) => _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndDispatch();
    }
}

/// <summary>
/// Bounded operator-stop monitoring (CR-RTH-04): polls the operator signal (Ctrl-C, STOP file) at a fixed
/// interval DURING cases, not only between them. A stop cancels the stop token, which cancels case waits and
/// eligible in-flight operations. It never calls AWS policy-management operations.
/// </summary>
public static class StopMonitor
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);

    public static async Task RunAsync(Func<bool> signal, StopController stop, TimeSpan interval, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval, TimeSpan.FromSeconds(5));
        while (!stop.IsStopped && !ct.IsCancellationRequested)
        {
            if (signal())
            {
                stop.RequestStop("operator stop signal");
                return;
            }

            try
            {
                await delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>A presigned probe grant. Held in memory only: it has no serializable surface and its ToString never
/// reveals the URL. It is never logged, persisted or written to evidence.</summary>
public sealed class ProbeGrant
{
    private readonly Uri _url;
    private int _used;

    public ProbeGrant(Uri url, string key, byte[] payload, string checksumBase64, DateTimeOffset mintedAt)
    {
        _url = url;
        Key = key;
        Payload = payload;
        ChecksumBase64 = checksumBase64;
        MintedAt = mintedAt;
    }

    public string Key { get; }

    public byte[] Payload { get; }

    public string ChecksumBase64 { get; }

    public DateTimeOffset MintedAt { get; }

    public bool Used => Volatile.Read(ref _used) == 1;

    internal Uri UseOnce() =>
        Interlocked.Exchange(ref _used, 1) == 0 ? _url : throw new InvalidOperationException("a probe grant is used at most once");

    public override string ToString() => "probe grant (key and URL withheld)";
}

/// <summary>The probe request's safe result: the provider response and the stored version id (if any).</summary>
public sealed record ProbeSend(ProviderResponse Response, string? VersionId);

/// <summary>Mints and sends probe grants for <c>stop-probe/&lt;RUN_ID&gt;/</c> with the upload signer.</summary>
public interface IProbeTransport
{
    Task<ProbeGrant> MintAsync(string key, byte[] payload, TimeSpan lifetime, DateTimeOffset mintedAt, CancellationToken ct);

    Task<ProbeSend> SendAsync(Uri grant, ProbeGrant probe, CancellationToken ct);
}

public enum ProbeVerdict
{
    StopEffective,
    DeniedCauseUnproven,
    StillAllowed,
    Inconclusive,
    NoGrantAvailable,
}

public sealed record ProbeResult(ProbeVerdict Verdict, int Attempts, string Reason, int? HttpStatus, string? ErrorCode, double? GrantAgeSeconds);

/// <summary>
/// The emergency-stop probe (runbook §6.5, CR-RVP-08).
/// <list type="bullet">
/// <item>Positive control at X-08: one bound PUT that must store a concrete version.</item>
/// <item>While tests run, a set of 3 fresh grants (distinct keys) is re-minted every 5 minutes (lifetime 15
/// minutes) by a background refresher, and never used.</item>
/// <item>After the stop, on operator command: one PUT per grant, at most 3 attempts spaced about 90 seconds apart,
/// each grant younger than 10 minutes.</item>
/// <item>StopEffective only on 403 AccessDenied attributed to an identity-policy explicit deny or an SCP.</item>
/// </list>
/// </summary>
public sealed class StopProbe(
    IProbeTransport transport, RequestBudget budget, StopController stop, IClock clock, string runId,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const int GrantsPerSet = 3;
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RemintInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxGrantAge = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan AttemptSpacing = TimeSpan.FromSeconds(90);
    public const int PayloadBytes = 16;

    private readonly object _gate = new();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private List<ProbeGrant> _current = [];
    private int _sequence;

    public bool PositiveControlPassed { get; private set; }

    public static byte[] Payload { get; } = "docrelay-probe!!"u8.ToArray();

    /// <summary>X-08: one real PUT with a fresh grant before any test. Must store one concrete version.</summary>
    public async Task<CaseOutcome> RunPositiveControlAsync(CancellationToken ct)
    {
        if (stop.IsStopped)
        {
            return CaseOutcome.NotTested("stop is active");
        }

        ProbeGrant grant;
        try
        {
            grant = await MintOneAsync(ct);
        }
        catch (InvalidOperationException)
        {
            return CaseOutcome.Blocked("probe grant could not be created (details withheld)");
        }

        var (reservation, denial) = budget.TryReserve(ProbeCost(), isStopProbe: true);
        if (reservation is null)
        {
            return CaseOutcome.Blocked($"probe budget: {denial}");
        }

        ProbeSend sent;
        try
        {
            sent = await transport.SendAsync(grant.UseOnce(), grant, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            sent = new ProbeSend(RemoteErrorClassifier.FromException(ex), null);
        }

        if (IsDefinitiveRefusal(sent.Response))
        {
            reservation.ReleaseStorage();
        }

        var outcome = CaseEvaluator.EvaluatePositive(sent.Response, Payloads.IsConcreteVersion(sent.VersionId));
        PositiveControlPassed = outcome.Status == CaseStatus.Passed;
        return outcome;
    }

    /// <summary>Re-mints the held set if it is older than the re-mint interval. Never after stop.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (stop.IsStopped)
        {
            throw new InvalidOperationException("no grant may be created after stop activation");
        }

        lock (_gate)
        {
            if (_current.Count == GrantsPerSet && clock.UtcNow - _current.Min(g => g.MintedAt) < RemintInterval)
            {
                return;
            }
        }

        var fresh = new List<ProbeGrant>();
        for (var i = 0; i < GrantsPerSet; i++)
        {
            fresh.Add(await MintOneAsync(ct));
        }

        lock (_gate)
        {
            _current = fresh;
        }
    }

    /// <summary>Background refresher: keeps a fresh grant set while the run is active (runbook §6.5).</summary>
    public async Task RunRefresherAsync(CancellationToken ct)
    {
        while (!stop.IsStopped && !ct.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(ct);
                await _delay(TimeSpan.FromSeconds(30), ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
            {
                return;
            }
        }
    }

    /// <summary>Runs on operator command after <c>drtest-stop</c> is confirmed attached. Uses held grants only.</summary>
    public async Task<ProbeResult> VerifyStopAsync(CancellationToken ct)
    {
        if (!stop.IsStopped)
        {
            return new(ProbeVerdict.Inconclusive, 0, "stop is not active", null, null, null);
        }

        if (!PositiveControlPassed)
        {
            return new(ProbeVerdict.Inconclusive, 0, "no positive control passed in this run", null, null, null);
        }

        List<ProbeGrant> held;
        lock (_gate)
        {
            held = _current.Where(g => !g.Used).OrderByDescending(g => g.MintedAt).Take(GrantsPerSet).ToList();
        }

        var attempts = 0;
        ProbeResult? last = null;
        foreach (var grant in held)
        {
            if (attempts > 0)
            {
                await _delay(AttemptSpacing, ct);
            }

            var age = clock.UtcNow - grant.MintedAt;
            if (age >= MaxGrantAge)
            {
                last = new(ProbeVerdict.Inconclusive, attempts, "probe grant older than 10 minutes", null, null, age.TotalSeconds);
                continue;
            }

            var (reservation, denial) = budget.TryReserve(ProbeCost(), isStopProbe: true);
            if (reservation is null)
            {
                return new(ProbeVerdict.Inconclusive, attempts, $"probe budget: {denial}", null, null, age.TotalSeconds);
            }

            attempts++;
            var sent = await transport.SendAsync(grant.UseOnce(), grant, ct);
            if (IsDefinitiveRefusal(sent.Response))
            {
                reservation.ReleaseStorage();
            }

            last = Classify(sent.Response, attempts, age);
            if (last.Verdict != ProbeVerdict.StillAllowed)
            {
                return last;
            }
        }

        return last ?? new(ProbeVerdict.NoGrantAvailable, 0, "no unused in-memory probe grant (process restarted or exhausted); real-authorization verification is INCONCLUSIVE", null, null, null);
    }

    public static ProbeResult Classify(ProviderResponse r, int attempts, TimeSpan age)
    {
        if (r.Kind == ResponseKind.Success)
        {
            return new(ProbeVerdict.StillAllowed, attempts, "the probe PUT still succeeds: the stop is not yet effective", r.HttpStatus, null, age.TotalSeconds);
        }

        if (RemoteErrorClassifier.IsInfrastructure(r) || r.Kind == ResponseKind.NotAttempted)
        {
            return new(ProbeVerdict.Inconclusive, attempts, $"infrastructure outcome ({r.Kind})", r.HttpStatus, r.ErrorCode, age.TotalSeconds);
        }

        if (r.HttpStatus == 403 && r.ErrorCode == ErrorCodes.AccessDenied && r.Detail == DenyDetail.RequestExpired)
        {
            return new(ProbeVerdict.Inconclusive, attempts, "the probe grant itself expired", 403, r.ErrorCode, age.TotalSeconds);
        }

        if (r.HttpStatus == 403 && r.ErrorCode == ErrorCodes.AccessDenied)
        {
            return r.Detail is DenyDetail.ExplicitDenyIdentityPolicy or DenyDetail.ExplicitDenyServiceControlPolicy
                ? new(ProbeVerdict.StopEffective, attempts, "AccessDenied attributed to an identity-policy explicit deny or an SCP", 403, r.ErrorCode, age.TotalSeconds)
                : new(ProbeVerdict.DeniedCauseUnproven, attempts, "AccessDenied without stop-control attribution", 403, r.ErrorCode, age.TotalSeconds);
        }

        return new(ProbeVerdict.Inconclusive, attempts, "unrelated refusal (signature, digest, KMS or other)", r.HttpStatus, r.ErrorCode, age.TotalSeconds);
    }

    /// <summary>Only a 400 or 403 refusal proves that nothing was stored; 5xx and transport outcomes stay charged.</summary>
    private static bool IsDefinitiveRefusal(ProviderResponse r) =>
        r.Kind == ResponseKind.ProviderError && r.HttpStatus is 400 or 403;

    private async Task<ProbeGrant> MintOneAsync(CancellationToken ct)
    {
        if (stop.IsStopped)
        {
            throw new InvalidOperationException("no grant may be created after stop activation");
        }

        var key = $"stop-probe/{runId}/{Interlocked.Increment(ref _sequence):D3}";
        return await transport.MintAsync(key, Payload, GrantLifetime, clock.UtcNow, ct);
    }

    private static OperationCost ProbeCost() =>
        new(RequestClass.PutClass, PayloadBytes, 0, NewStoredObjects: 1, NewStoredBytes: PayloadBytes, EstimatedKmsRequests: 1);
}
