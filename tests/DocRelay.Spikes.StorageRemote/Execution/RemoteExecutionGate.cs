using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Security;

namespace DocRelay.Spikes.StorageRemote.Execution;

public enum GateState
{
    /// <summary>No remote opt-in variable is present. Remote tests are skipped; nothing AWS-related is touched.</summary>
    NotOptedIn,

    /// <summary>Some opt-in was supplied but it is incomplete or invalid. The run fails closed.</summary>
    Invalid,

    /// <summary>Every offline condition (H-01..H-05 stage 1, X-00) holds. Network stages may begin.</summary>
    Open,
}

public sealed record GateDecision(
    GateState State,
    IReadOnlyList<string> Reasons,
    RemoteRunConfiguration? Configuration = null,
    ResourceManifest? Manifest = null,
    string? ManifestSha256 = null)
{
    /// <summary>True only for decisions produced by <see cref="RemoteExecutionGate.Evaluate"/>; a hand-constructed
    /// "Open" decision cannot unlock the client factory or the preflight.</summary>
    public bool IssuedByGate { get; internal init; }

    /// <summary>The validated operator evidence, when the scope contains an operator-dependent case.</summary>
    public OperatorEvidenceDocument? OperatorEvidence { get; internal init; }
}

/// <summary>
/// H-01/H-02/H-03(a)/H-05: the offline remote-execution gate. It reads only environment variables by name and
/// the two operator-named JSON files. It never constructs an AWS client, never resolves a profile, never touches
/// credential caches and performs no network or DNS operation. Remote execution needs ALL of:
/// <list type="number">
/// <item><c>DOCRELAY_REMOTE_HARNESS_MODE=phase1-execute</c> (explicit enablement);</item>
/// <item><c>DOCRELAY_REMOTE_RUN_CONFIG</c> naming a valid run configuration (run id, account, profile, Region,
/// phase, scope, authorization reference, limits, manifest path);</item>
/// <item><c>DOCRELAY_REMOTE_INVOCATION</c> equal to the run id (the dedicated invocation token typed by the
/// operator);</item>
/// <item>a valid, in-window manifest matching the configuration;</item>
/// <item>no CI context, no forbidden credential, endpoint, CA or proxy variables, no conflicting profile or
/// Region.</item>
/// </list>
/// No single variable is sufficient.
/// </summary>
public sealed class RemoteExecutionGate(IEnvironmentSource env, IFileSource files, IClock clock)
{
    public GateDecision Evaluate()
    {
        var mode = env.Get(HarnessConstants.ModeVariable);
        var configPath = env.Get(HarnessConstants.RunConfigVariable);
        var invocation = env.Get(HarnessConstants.InvocationVariable);
        var anySupplied = !string.IsNullOrEmpty(mode) || !string.IsNullOrEmpty(configPath) || !string.IsNullOrEmpty(invocation);
        if (!anySupplied)
        {
            return new GateDecision(GateState.NotOptedIn,
                ["remote AWS execution is not authorized in this invocation (no opt-in); zero AWS requests were made"]);
        }

        var problems = new List<string>();
        if (mode != HarnessConstants.ModeValue)
        {
            problems.Add($"{HarnessConstants.ModeVariable} is missing or not the supported mode");
        }

        if (string.IsNullOrEmpty(configPath))
        {
            problems.Add($"{HarnessConstants.RunConfigVariable} is missing");
        }

        if (string.IsNullOrEmpty(invocation))
        {
            problems.Add($"{HarnessConstants.InvocationVariable} is missing");
        }

        if (problems.Count > 0 || configPath is null)
        {
            return Invalid(problems);
        }

        if (!files.Exists(configPath))
        {
            return Invalid(["run configuration file does not exist"]);
        }

        var (config, configError) = StrictJson.TryParse<RemoteRunConfiguration>(files.ReadAllText(configPath));
        if (config is null)
        {
            return Invalid([$"run configuration: {configError}"]);
        }

        problems.AddRange(RunConfigurationValidator.Validate(config));
        if (!string.Equals(invocation, config.RunId, StringComparison.Ordinal))
        {
            problems.Add($"{HarnessConstants.InvocationVariable} does not equal the run id");
        }

        problems.AddRange(TargetValidator.CheckEnvironment(env, config.OperatorProfile));
        if (problems.Count > 0)
        {
            return Invalid(problems);
        }

        if (!files.Exists(config.ManifestPath))
        {
            return Invalid(["manifest file does not exist"]);
        }

        var manifestText = files.ReadAllText(config.ManifestPath);
        var (manifest, manifestError) = StrictJson.TryParse<ResourceManifest>(manifestText);
        if (manifest is null)
        {
            return Invalid([$"manifest: {manifestError}"]);
        }

        var manifestProblems = ManifestValidator.Validate(manifest, config, clock.UtcNow);
        if (manifestProblems.Count > 0)
        {
            return Invalid(manifestProblems);
        }

        // CR-RTH-05: scope structure, mechanism selection and prerequisites (readiness is checked by the harness).
        var scopeProblems = RunScope.ValidateStructure(config);
        if (scopeProblems.Count > 0)
        {
            return Invalid(scopeProblems);
        }

        string hash;
        try
        {
            hash = CanonicalJson.Sha256Hex(manifestText);
        }
        catch (System.Text.Json.JsonException)
        {
            return Invalid(["manifest could not be canonicalized"]);
        }

        // Operator evidence handoff: required, complete, bound and reviewed BEFORE any network stage.
        OperatorEvidenceDocument? operatorEvidence = null;
        if (config.CaseScope.Any(OperatorEvidenceValidator.OperatorDependentCases.Contains))
        {
            if (string.IsNullOrWhiteSpace(config.OperatorEvidencePath) || !files.Exists(config.OperatorEvidencePath))
            {
                return Invalid(["operator evidence is required for an operator-dependent case in scope and is missing"]);
            }

            var (evidence, evidenceError) = StrictJson.TryParse<OperatorEvidenceDocument>(files.ReadAllText(config.OperatorEvidencePath));
            if (evidence is null)
            {
                return Invalid([$"operator evidence: {evidenceError}"]);
            }

            var evidenceProblems = OperatorEvidenceValidator.Validate(evidence, config, manifest, hash, clock.UtcNow);
            if (evidenceProblems.Count > 0)
            {
                return Invalid(evidenceProblems);
            }

            operatorEvidence = evidence;
        }

        return new GateDecision(GateState.Open, ["offline gates passed (X-00)"], config, manifest, hash) { IssuedByGate = true, OperatorEvidence = operatorEvidence };
    }

    private static GateDecision Invalid(IReadOnlyList<string> problems) =>
        new(GateState.Invalid, problems.Count == 0 ? ["remote opt-in is invalid"] : problems);
}
