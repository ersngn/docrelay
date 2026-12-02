using System.Text.RegularExpressions;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;

namespace DocRelay.Spikes.StorageRemote.Execution;

/// <summary>
/// The operator evidence handoff (owner decision of 2026-12-02 for RV-01, and the RV-07.3 diagnostics simulation).
/// <para><b>What it is.</b> A sanitized record of steps that ONLY a human operator may perform in a separately
/// authorized sandbox (the setup-admin public-policy attempt; the H4 policy simulation). The harness never performs
/// them and never mutates a policy.</para>
/// <para><b>Trust boundary.</b> This JSON is operator-authored. Validating it proves only that it is complete,
/// internally consistent and bound to THIS run, manifest and reviewed configuration; it does NOT prove that an AWS
/// action happened. Proof rests on the human review named in <see cref="OperatorEvidenceReview"/>: the owner
/// reviews the operator's raw, unsanitized records (kept off the repository and out of agent contexts) against
/// this document before the run, and records the review reference. The harness checks that the reference exists
/// and is later than every observation; it cannot check the review's content.</para>
/// <para>It is a separate evidence class (OPERATOR_OBSERVED / SIMULATED_POLICY_EVALUATION), never merged with
/// configuration evidence (E-cfg) or harness-observed provider evidence.</para>
/// </summary>
public sealed record OperatorEvidenceDocument(
    int SchemaVersion,
    string RunId,
    string ManifestSha256,
    string AuthorizationReference,
    OperatorEvidenceReview Review,
    IReadOnlyList<PublicPolicyAttempt> PublicPolicyAttempts,
    IReadOnlyList<PolicySimulation> PolicySimulations);

/// <param name="ReviewerRole">A role, never a person's name (for example "owner").</param>
/// <param name="ReviewReference">The owner's review record id.</param>
public sealed record OperatorEvidenceReview(string ReviewerRole, DateTimeOffset ReviewedAt, string ReviewReference, bool RawRecordsReviewed);

public sealed record ReviewedHashes(string Policy, string PublicAccessBlock);

/// <summary>An HTTP outcome reduced to safe fields; <see cref="Attribution"/> is an enum value, never message text.</summary>
public sealed record SanitizedOutcome(string Action, int HttpStatus, string ErrorCode, string Attribution);

/// <summary>
/// RV-01 negative control, per manifest bucket, performed by the setup admin AFTER setup and BEFORE any object
/// (including X-08 probe objects) exists, with account- and bucket-level Block Public Access ON:
/// 1. positive control: re-apply the reviewed private policy unchanged → accepted (proves the permission);
/// 2. attempt: put a public policy → refused with 403 AccessDenied attributed to BlockPublicPolicy;
/// 3. configuration hashes before and after equal the manifest (nothing changed).
/// </summary>
public sealed record PublicPolicyAttempt(
    string Bucket,
    DateTimeOffset ObservedAt,
    string SetupState,
    int ObjectVersionsPresent,
    bool AccountPublicAccessBlockAllOn,
    bool BucketPublicAccessBlockAllOn,
    ReviewedHashes ConfigurationBefore,
    ReviewedHashes ConfigurationAfter,
    SanitizedOutcome PositiveControl,
    SanitizedOutcome Attempt);

/// <summary>RV-07.3 supplementary evidence: the H4 diagnostics simulation of a runtime role's policy WITHOUT the
/// permissions boundary for the bucket-configuration write actions. SIMULATED_POLICY_EVALUATION only.</summary>
public sealed record PolicySimulation(string RoleAlias, DateTimeOffset SimulatedAt, bool WithoutBoundary, int ActionsEvaluated, int ActionsAllowed);

public static partial class OperatorEvidenceValidator
{
    public const int SupportedSchemaVersion = 1;
    public const string BeforeAnyObject = "after-setup-before-any-object-upload";
    public const string BlockPublicPolicy = "BlockPublicPolicy";
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>Cases whose required evidence includes an operator-performed step.</summary>
    public static IReadOnlySet<string> OperatorDependentCases { get; } = new HashSet<string>(StringComparer.Ordinal) { "RV-01", "RV-07.3" };

    /// <summary>The bucket-configuration write actions RV-07.3 simulates (one per configuration kind).</summary>
    public const int RequiredSimulatedActions = 8;

    public static IReadOnlyList<string> RuntimeRoles { get; } = ["upl", "upl-alt", "sv", "sv-disc", "pe", "dl", "api", "del"];

    [GeneratedRegex("^[A-Za-z0-9._:/#-]{3,128}$")]
    private static partial Regex ReferencePattern();

    /// <summary>Offline validation before any network stage. Messages name fields and logical names only.</summary>
    public static IReadOnlyList<string> Validate(
        OperatorEvidenceDocument doc, RemoteRunConfiguration config, ResourceManifest manifest, string manifestSha256, DateTimeOffset now)
    {
        var problems = new List<string>();
        var scope = config.CaseScope.ToHashSet(StringComparer.Ordinal);
        if (doc.SchemaVersion != SupportedSchemaVersion)
        {
            problems.Add("operator evidence schemaVersion is not supported");
        }

        if (doc.RunId != config.RunId || doc.ManifestSha256 != manifestSha256)
        {
            problems.Add("operator evidence is not bound to this run id and approved manifest");
        }

        if (doc.AuthorizationReference != manifest.AuthorizationReference || doc.AuthorizationReference != config.AuthorizationReference)
        {
            problems.Add("operator evidence authorization reference differs from the run authorization");
        }

        var review = doc.Review;
        if (review is null || !review.RawRecordsReviewed || !ReferencePattern().IsMatch(review.ReviewReference ?? "")
            || review.ReviewerRole is not ("owner" or "security-reviewer"))
        {
            problems.Add("operator evidence has no completed human review (owner or security reviewer; raw records reviewed; review reference)");
        }

        var observations = doc.PublicPolicyAttempts.Select(a => a.ObservedAt).Concat(doc.PolicySimulations.Select(s => s.SimulatedAt)).ToList();
        if (review is not null && observations.Any(o => review.ReviewedAt < o))
        {
            problems.Add("the review predates an observation");
        }

        if (review is not null && review.ReviewedAt > now)
        {
            problems.Add("the review is dated in the future");
        }

        if (scope.Contains("RV-01"))
        {
            ValidatePublicPolicyAttempts(doc, manifest, now, problems);
        }

        if (scope.Contains("RV-07.3"))
        {
            ValidateSimulations(doc, manifest, now, problems);
        }

        return problems;
    }

    private static void ValidatePublicPolicyAttempts(OperatorEvidenceDocument doc, ResourceManifest manifest, DateTimeOffset now, List<string> problems)
    {
        foreach (var bucket in manifest.Buckets)
        {
            var attempts = doc.PublicPolicyAttempts.Where(a => a.Bucket == bucket.LogicalName).ToList();
            if (attempts.Count != 1)
            {
                problems.Add($"RV-01 {bucket.LogicalName}: exactly one public-policy attempt record is required");
                continue;
            }

            var a = attempts[0];
            var expected = new ReviewedHashes(bucket.ConfigurationHashes.Policy, bucket.ConfigurationHashes.PublicAccessBlock);
            if (a.ConfigurationBefore != expected || a.ConfigurationAfter != expected)
            {
                problems.Add($"RV-01 {bucket.LogicalName}: reviewed policy or BPA hash differs before or after the attempt");
            }

            if (!a.AccountPublicAccessBlockAllOn || !a.BucketPublicAccessBlockAllOn)
            {
                problems.Add($"RV-01 {bucket.LogicalName}: account and bucket Block Public Access must both be fully on");
            }

            if (a.SetupState != BeforeAnyObject || a.ObjectVersionsPresent != 0)
            {
                problems.Add($"RV-01 {bucket.LogicalName}: the attempt must precede any object upload (no versions present)");
            }

            if (a.ObservedAt < manifest.LastSetupChange || a.ObservedAt > now || now - a.ObservedAt > MaxAge
                || a.ObservedAt < manifest.Window.NotBefore || a.ObservedAt > manifest.Window.NotAfter)
            {
                problems.Add($"RV-01 {bucket.LogicalName}: observation is stale, outside the window, before the last setup change or in the future");
            }

            if (a.PositiveControl is not { Action: "put-reviewed-private-policy", HttpStatus: >= 200 and < 300 })
            {
                problems.Add($"RV-01 {bucket.LogicalName}: the setup-admin positive control (re-applying the reviewed private policy) did not succeed");
            }

            if (a.Attempt is not { Action: "put-public-policy", HttpStatus: 403, ErrorCode: "AccessDenied", Attribution: BlockPublicPolicy })
            {
                // A generic IAM, SCP or RCP denial (or an acceptance) never establishes the BPA invariant.
                problems.Add($"RV-01 {bucket.LogicalName}: the public-policy attempt was not refused with 403 AccessDenied attributed to BlockPublicPolicy");
            }
        }
    }

    private static void ValidateSimulations(OperatorEvidenceDocument doc, ResourceManifest manifest, DateTimeOffset now, List<string> problems)
    {
        foreach (var role in RuntimeRoles)
        {
            var sims = doc.PolicySimulations.Where(s => s.RoleAlias == role).ToList();
            if (sims.Count != 1)
            {
                problems.Add($"RV-07.3 {role}: exactly one policy simulation record is required");
                continue;
            }

            var s = sims[0];
            if (!s.WithoutBoundary || s.ActionsEvaluated != RequiredSimulatedActions || s.ActionsAllowed < 0 || s.ActionsAllowed > s.ActionsEvaluated)
            {
                problems.Add($"RV-07.3 {role}: the simulation must evaluate all {RequiredSimulatedActions} configuration writes without the boundary");
            }

            if (s.SimulatedAt < manifest.LastSetupChange || s.SimulatedAt > now || now - s.SimulatedAt > MaxAge)
            {
                problems.Add($"RV-07.3 {role}: simulation is stale, before the last setup change or in the future");
            }
        }
    }

    /// <summary>The operator part of a case, from gate-validated evidence: never harness-observed provider evidence.</summary>
    public static Results.CaseOutcome Summarize(string caseId, OperatorEvidenceDocument? doc, ResourceManifest manifest)
    {
        if (doc is null)
        {
            return Results.CaseOutcome.Blocked($"{caseId}: operator evidence is required and was not supplied");
        }

        if (caseId == "RV-01")
        {
            return manifest.Buckets.All(b => doc.PublicPolicyAttempts.Any(a => a.Bucket == b.LogicalName && a.Attempt.Attribution == BlockPublicPolicy))
                ? new Results.CaseOutcome(Results.CaseStatus.Passed, "OPERATOR_OBSERVED (validated, human-reviewed): the setup admin's public-policy attempt was refused by BlockPublicPolicy on every bucket; reviewed configuration unchanged")
                : Results.CaseOutcome.Blocked("RV-01: operator evidence does not cover every bucket");
        }

        if (caseId == "RV-07.3")
        {
            var allowing = doc.PolicySimulations.Where(s => s.ActionsAllowed > 0).Select(s => s.RoleAlias).ToList();
            return allowing.Count == 0
                ? new Results.CaseOutcome(Results.CaseStatus.Passed, "SIMULATED_POLICY_EVALUATION (operator H4, without the boundary): no runtime role policy allows a bucket-configuration write")
                : new Results.CaseOutcome(Results.CaseStatus.Failed, $"SIMULATED_POLICY_EVALUATION: role policies of {string.Join(',', allowing)} allow configuration writes; only the boundary prevents them");
        }

        return Results.CaseOutcome.Blocked($"{caseId} is not operator-dependent");
    }
}
