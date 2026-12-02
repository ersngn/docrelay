namespace DocRelay.Spikes.StorageRemote.Results;

/// <summary>Contract-case result statuses (H-06). Kept distinct from the case registry's implementation status.</summary>
public enum CaseStatus
{
    Passed,
    Failed,
    Inconclusive,
    NotTested,
    Blocked,
    CharacterizedLimitation,
    DeniedCauseUnproven,

    /// <summary>Aggregate status only (never returned by a case body): every IMPLEMENTED subcheck passed, but
    /// the matrix row is only partially implemented, so the parent case stays open. Never a pass.</summary>
    Incomplete,
}

/// <param name="HttpStatus">The deciding request's status (evidence E-std), if any.</param>
/// <param name="ErrorCode">The deciding request's allowlisted provider code, recorded even when outside the
/// case's expectation table.</param>
/// <param name="Detail">The parsed denial context.</param>
public sealed record CaseOutcome(CaseStatus Status, string Reason, int? HttpStatus = null, string? ErrorCode = null, DenyDetail Detail = DenyDetail.None)
{
    public static CaseOutcome Blocked(string reason) => new(CaseStatus.Blocked, reason);

    public static CaseOutcome NotTested(string reason) => new(CaseStatus.NotTested, reason);
}

/// <summary>One acceptable (HTTP status, provider error code) pair for a specific negative case.</summary>
public sealed record AcceptedDenial(int HttpStatus, string ErrorCode);

/// <summary>
/// The per-case expectation table. <see cref="Hypothesis"/> states that the codes are expected from AWS
/// documentation or SeaweedFS behaviour, NOT yet observed on AWS. Unlisted codes never pass.
/// </summary>
public sealed record DenialExpectation(
    IReadOnlyList<AcceptedDenial> Accepted,
    IReadOnlySet<DenyDetail>? RequiredDetail,
    string Hypothesis);

/// <summary>Deterministic evaluation of positive and negative contract checks (H-06).</summary>
public static class CaseEvaluator
{
    /// <summary>
    /// A negative authorization or integrity check passes only if: (1) its positive control passed in the same
    /// run, (2) the negative operation was actually attempted, (3) status and (4) code are in the case's table,
    /// (5) the denial is attributed when the case requires it, and (6) side effects match the invariant.
    /// </summary>
    public static CaseOutcome EvaluateNegative(
        CaseOutcome positiveControl, ProviderResponse response, DenialExpectation expectation, bool sideEffectsAsExpected)
    {
        CaseOutcome With(CaseStatus status, string reason) => new(status, reason, response.HttpStatus, response.ErrorCode, response.Detail);

        if (positiveControl.Status != CaseStatus.Passed)
        {
            return With(CaseStatus.Inconclusive, "positive control did not pass in this run");
        }

        if (response.Kind == ResponseKind.NotAttempted)
        {
            return With(CaseStatus.NotTested, "negative operation was not attempted");
        }

        if (RemoteErrorClassifier.IsInfrastructure(response))
        {
            return With(CaseStatus.Inconclusive, $"infrastructure outcome ({response.Kind}) is never security evidence");
        }

        if (response.Kind == ResponseKind.Success)
        {
            return With(CaseStatus.Failed, "the operation expected to be refused succeeded");
        }

        if (!sideEffectsAsExpected)
        {
            return With(CaseStatus.Failed, "the refusal left an unexpected storage side effect");
        }

        var listed = expectation.Accepted.Any(a => a.HttpStatus == response.HttpStatus && a.ErrorCode == response.ErrorCode);
        if (!listed)
        {
            return With(CaseStatus.Inconclusive, "refused with a status or code outside this case's expectation table; review required");
        }

        if (expectation.RequiredDetail is { Count: > 0 } required && !required.Contains(response.Detail))
        {
            return With(CaseStatus.DeniedCauseUnproven, "refused as expected but the intended control is not attributed");
        }

        return With(CaseStatus.Passed, "refused with an expected code and attribution; side effects as expected");
    }

    /// <summary>A positive check passes only on provider success with the expected side effects.</summary>
    public static CaseOutcome EvaluatePositive(ProviderResponse response, bool sideEffectsAsExpected)
    {
        CaseOutcome With(CaseStatus status, string reason) => new(status, reason, response.HttpStatus, response.ErrorCode, response.Detail);

        if (response.Kind == ResponseKind.NotAttempted)
        {
            return With(CaseStatus.NotTested, "operation was not attempted");
        }

        if (RemoteErrorClassifier.IsInfrastructure(response))
        {
            return With(CaseStatus.Inconclusive, $"infrastructure outcome ({response.Kind})");
        }

        if (response.Kind != ResponseKind.Success)
        {
            return With(CaseStatus.Failed, "an operation that must succeed was refused");
        }

        return sideEffectsAsExpected
            ? With(CaseStatus.Passed, "succeeded with the expected side effects")
            : With(CaseStatus.Failed, "succeeded but the side effects differ from the invariant");
    }

    /// <summary>A side-effect observation (for example a version count) was unavailable: never FAILED, never a pass.</summary>
    public static CaseOutcome SideEffectUnavailable(string what) =>
        new(CaseStatus.Inconclusive, $"side-effect observation unavailable ({what})");

    /// <summary>For characterization cases (for example RV-23d): records what the provider does without
    /// claiming a security pass.</summary>
    public static CaseOutcome Characterize(ProviderResponse response, string observation) =>
        RemoteErrorClassifier.IsInfrastructure(response) || response.Kind == ResponseKind.NotAttempted
            ? new(CaseStatus.Inconclusive, $"characterization not observed ({response.Kind})", response.HttpStatus, response.ErrorCode, response.Detail)
            : new(CaseStatus.CharacterizedLimitation, observation, response.HttpStatus, response.ErrorCode, response.Detail);

    /// <summary>Combines subchecks: any FAILED → FAILED; any other non-pass → the first non-pass; all passed → PASSED.</summary>
    public static CaseOutcome Combine(IReadOnlyList<CaseOutcome> parts)
    {
        if (parts.Count == 0)
        {
            return new(CaseStatus.NotTested, "no checks ran");
        }

        var failed = parts.FirstOrDefault(p => p.Status == CaseStatus.Failed);
        if (failed is not null)
        {
            return failed;
        }

        return parts.FirstOrDefault(p => p.Status != CaseStatus.Passed) ?? new(CaseStatus.Passed, "all checks passed");
    }
}
