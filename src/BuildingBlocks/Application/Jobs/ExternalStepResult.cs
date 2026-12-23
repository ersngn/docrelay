using System.Text.RegularExpressions;

namespace DocRelay.BuildingBlocks.Application.Jobs;

/// <summary>
/// The classified result of an external step, or of preparing one (ADR-016 Amendment A2). It carries stable codes only, never
/// provider text, an address or content, so its generated text is safe to log.
/// </summary>
public sealed partial record ExternalStepResult
{
    private ExternalStepResult(ExternalStepResultKind kind, string code, string? jobErrorCode)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!CodePattern().IsMatch(code))
        {
            throw new ArgumentException("A result code has 1 to 80 characters a-z, 0-9 and _.", nameof(code));
        }

        Kind = kind;
        Code = code;
        JobErrorCode = jobErrorCode;
    }

    /// <summary>The provider confirmed acceptance.</summary>
    public static ExternalStepResult Accepted { get; } = new(ExternalStepResultKind.Accepted, "accepted", null) { ProviderAnswered = true };

    /// <summary>The provider may have accepted the request.</summary>
    public static ExternalStepResult Unknown { get; } = new(ExternalStepResultKind.Unknown, JobErrorCodes.OutcomeUnknown, JobErrorCodes.OutcomeUnknown);

    public ExternalStepResultKind Kind { get; }

    /// <summary>The precise stable code, for the module's own rows.</summary>
    public string Code { get; }

    /// <summary>The code of a job that ends dead with this result (one of <see cref="JobErrorCodes.All"/>); null when it does not decide one.</summary>
    public string? JobErrorCode { get; }

    /// <summary>The provider gave a definite answer in this step (it is reachable and answering). Can be set together with
    /// <see cref="ProviderUnavailable"/>, for example for a rejected login; the lane then pauses.</summary>
    public bool ProviderAnswered { get; private init; }

    /// <summary>Every request would fail right now (connection, TLS, authentication): the lane pauses.</summary>
    public bool ProviderUnavailable { get; private init; }

    /// <summary>A lower bound for the delay before the next attempt; the backoff applies when it is longer. Once the result is recorded the
    /// bound holds also after a crash or a failed queue update. It is a constant of the module, never a value a provider sent: it also
    /// sets how long the job's queue entry is held.</summary>
    public TimeSpan MinimumRetryDelay { get; private init; }

    /// <summary>Only for a request that was <b>definitely</b> not accepted; anything less certain is <see cref="Unknown"/>.</summary>
    public static ExternalStepResult NotAccepted(string code, bool providerAnswered = false, bool providerUnavailable = false, TimeSpan? minimumRetryDelay = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumRetryDelay ?? TimeSpan.Zero, TimeSpan.Zero);
        return new ExternalStepResult(ExternalStepResultKind.NotAccepted, code, null)
        {
            ProviderAnswered = providerAnswered,
            ProviderUnavailable = providerUnavailable,
            MinimumRetryDelay = minimumRetryDelay ?? TimeSpan.Zero,
        };
    }

    public static ExternalStepResult Refused(string code, string jobErrorCode = JobErrorCodes.ProviderRefused, bool providerAnswered = false) =>
        JobErrorCodes.All.Contains(jobErrorCode)
            ? new ExternalStepResult(ExternalStepResultKind.Refused, code, jobErrorCode) { ProviderAnswered = providerAnswered }
            : throw new ArgumentException("Not a job error code.", nameof(jobErrorCode));

    [GeneratedRegex(@"\A[a-z0-9_]{1,80}\z")]
    private static partial Regex CodePattern();
}
