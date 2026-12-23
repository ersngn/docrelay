using System.Globalization;
using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary><c>job_status</c> (Database Design §09). <c>Failed</c> means "retry scheduled".</summary>
public enum JobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Dead,
    Cancelled,
}

public static class JobStatuses
{
    public static string ToWire(JobStatus status) => status switch
    {
        JobStatus.Queued => "queued",
        JobStatus.Running => "running",
        JobStatus.Succeeded => "succeeded",
        JobStatus.Failed => "failed",
        JobStatus.Dead => "dead",
        JobStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static JobStatus FromWire(string value) => value switch
    {
        "queued" => JobStatus.Queued,
        "running" => JobStatus.Running,
        "succeeded" => JobStatus.Succeeded,
        "failed" => JobStatus.Failed,
        "dead" => JobStatus.Dead,
        "cancelled" => JobStatus.Cancelled,
        _ => throw new InvalidOperationException("Unknown job status."),
    };

    public static bool IsTerminal(JobStatus status) => status is JobStatus.Succeeded or JobStatus.Dead or JobStatus.Cancelled;
}

/// <summary>Redacted, stable failure codes (ADR-016 §4.7). Never exception text, payload, PII or tokens.</summary>
public static class JobErrorCodes
{
    public const string AttemptsExhausted = "attempts_exhausted";
    public const string HandlerFailed = "handler_failed";
    public const string PayloadInvalid = "payload_invalid";
    public const string Timeout = "timeout";
    public const string ScopeMismatch = "scope_mismatch";
    public const string OutcomeUnknown = "outcome_unknown";

    /// <summary>The provider refused the request, definitely and finally (Amendment A2).</summary>
    public const string ProviderRefused = "provider_refused";

    /// <summary>The work was no longer allowed to run when it was claimed (Amendment A2).</summary>
    public const string Expired = "expired";

    public static IReadOnlyList<string> All { get; } =
        [AttemptsExhausted, HandlerFailed, PayloadInvalid, Timeout, ScopeMismatch, OutcomeUnknown, ProviderRefused, Expired];
}

/// <summary>
/// How a job type with an external step treats ambiguous provider outcomes (ADR-016 §8). There is no default:
/// a job type that has an external step without a declared policy fails registration.
/// </summary>
public enum ExternalOutcomePolicy
{
    /// <summary>DB-only job type: no external step.</summary>
    None,
    RetryWithProviderIdempotency,
    ReconcileBeforeRetry,
    DeadLetterOnAmbiguous,
}

/// <summary>
/// A scheduler claim, created only by the Worker host from a <c>dispatch_queue</c> claim result. The hint is a
/// selector; <see cref="ILeaseVerifier"/> and the database binding make it authority (ADR-016 §5).
/// </summary>
public sealed record ClaimedPointer(Guid PointerId, Guid WorkspaceHintId, Guid JobId, Guid LeaseToken, int Attempt, int MaxAttempts)
{
    /// <summary>The lane the pointer was enqueued in (Amendment A2).</summary>
    public JobLane Lane { get; init; }

    public bool IsLastAttempt => Attempt >= MaxAttempts;
}

/// <summary>Read-only lease check on the scheduler connection (ADR-016 §4.4); the only call allowed inside a unit of work.</summary>
public interface ILeaseVerifier
{
    Task<bool> IsHeldAsync(ClaimedPointer pointer, CancellationToken cancellationToken);
}

public enum StartJobResult
{
    Started,
    AlreadyStarted,
    Superseded,
    AlreadyTerminal,
    LeaseLost,
}

/// <summary>Reference-only job descriptor returned by StartJob (no secrets).</summary>
public sealed record JobDescriptor(Guid JobId, string JobType, Guid ResourceId, string IdempotencyKey);

public sealed record StartJobOutcome(StartJobResult Result, JobStatus Status, JobDescriptor? Descriptor);

public sealed record StartJobCommand(ClaimedPointer Pointer) : ICommand<StartJobOutcome>;

public enum JobCompletionKind
{
    Succeeded,
    RetryScheduled,
}

public enum CompleteJobResult
{
    Completed,
    AlreadyTerminal,
    Superseded,
    LeaseLost,
}

public sealed record CompleteJobOutcome(CompleteJobResult Result, JobStatus Status)
{
    /// <summary>The effective result the module recorded (job types with an external step only); it can differ from the one passed in.</summary>
    public ExternalStepResult? Recorded { get; init; }

    /// <summary>The type of a job that this command finalized as dead; null otherwise.</summary>
    public string? DeadJobType { get; init; }
}

/// <summary>
/// Completes attempt <see cref="ClaimedPointer.Attempt"/>: job row lock, attempt fence, DB effect, lease
/// re-verification under the lock, terminal state (ADR-016 §4.6). For a job type with an external step it records
/// <see cref="External"/> instead, and the effective result decides the job status, <c>dead</c> included (Amendment A2).
/// </summary>
public sealed record CompleteJobCommand(ClaimedPointer Pointer, JobCompletionKind Kind, string? ErrorCode = null) : ICommand<CompleteJobOutcome>
{
    /// <summary>The result of the external step; required for, and only for, a job type with one.</summary>
    public ExternalStepResult? External { get; init; }

    /// <summary>Records the result of an external step.</summary>
    public static CompleteJobCommand Record(ClaimedPointer pointer, ExternalStepResult result) =>
        new(pointer, JobCompletionKind.Succeeded) { External = result };
}

/// <summary>
/// Fenced dead-letter finalization (ADR-016 §4.7). For a job type with an external step it carries no result: it serves the exhausted
/// claim and jobs that cannot run (Amendment A2).
/// </summary>
public sealed record FinalizeDeadJobCommand(ClaimedPointer Pointer, string ErrorCode) : ICommand<CompleteJobOutcome>;

/// <summary>Safe job status model: no payload, no tokens, error code only.</summary>
public sealed record JobStatusView(Guid JobId, string JobType, JobStatus Status, int Attempt, string? LastErrorCode, DateTimeOffset CreatedAt);

/// <summary>
/// Body of a 202 Accepted response (OpenAPI <c>JobReceipt</c>: <c>id</c>, <c>status</c> ∈ {queued, running},
/// <c>statusUrl</c>). The status URL is the <b>owning feature endpoint's</b> concrete resource; F04 defines none.
/// </summary>
public sealed record JobReceipt
{
    public JobReceipt(Guid id, JobStatus status, string statusUrl)
    {
        if (status is not (JobStatus.Queued or JobStatus.Running))
        {
            throw new ArgumentOutOfRangeException(nameof(status), "A job receipt reports only queued or running.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(statusUrl);
        if (statusUrl.Length > 500 || !statusUrl.StartsWith("/api/v1/", StringComparison.Ordinal)
            || statusUrl.Contains('{', StringComparison.Ordinal) || statusUrl.Contains('}', StringComparison.Ordinal)
            || statusUrl.Contains("//", StringComparison.Ordinal) || statusUrl.Contains("..", StringComparison.Ordinal)
            || statusUrl.Contains('?', StringComparison.Ordinal) || statusUrl.Contains('#', StringComparison.Ordinal))
        {
            throw new ArgumentException("The status URL must be a concrete /api/v1/ resource path (no templates, query or fragments).", nameof(statusUrl));
        }

        Id = id == Guid.Empty ? throw new ArgumentException("A job id is required.", nameof(id)) : id;
        Status = status;
        StatusUrl = statusUrl;
    }

    public Guid Id { get; }

    public JobStatus Status { get; }

    public string StatusUrl { get; }
}

/// <summary>Full-jitter exponential backoff (ADR-016 §4.5): random(0, min(cap, base · 2^(attempt−1))).</summary>
public sealed class RetryBackoffOptions
{
    public TimeSpan Base { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan Cap { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan Delay(int attempt, double unitRandom)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(unitRandom);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(unitRandom, 1d);
        var exponent = Math.Min(attempt - 1, 30);
        var ceiling = Math.Min(Cap.TotalMilliseconds, Base.TotalMilliseconds * Math.Pow(2, exponent));
        return TimeSpan.FromMilliseconds(Math.Floor(ceiling * unitRandom));
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"base={Base} cap={Cap}");
}
