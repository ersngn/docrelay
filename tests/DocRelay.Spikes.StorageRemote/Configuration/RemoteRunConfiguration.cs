using System.Text.RegularExpressions;

namespace DocRelay.Spikes.StorageRemote.Configuration;

/// <summary>
/// The operator's run configuration (a local JSON file named by <c>DOCRELAY_REMOTE_RUN_CONFIG</c>). It never
/// contains credentials. The account id it carries stays on the operator's workstation.
/// </summary>
public sealed record RemoteRunConfiguration(
    int SchemaVersion,
    string RunId,
    string ExpectedAccountId,
    string OperatorProfile,
    string Region,
    string Phase,
    string AuthorizationReference,
    string ManifestPath,
    IReadOnlyList<string> CaseScope,
    RunLimits Limits,
    string RunKind,
    IReadOnlyList<string> SelectedMechanismSets,
    string RunDirectory,
    string OperatorEvidencePath);

/// <summary>Run kinds (CR-RTH-05). A full Phase 1 run must cover the whole required plan; a characterization
/// run is an explicitly authorized narrower scope whose prerequisites must still be in scope.</summary>
public static class RunKinds
{
    public const string FullPhase1 = "full-phase1";
    public const string Characterization = "characterization";
}

public static partial class RunConfigurationValidator
{
    public const int SupportedSchemaVersion = 2;

    [GeneratedRegex("^d01-[0-9]{8}-[0-9a-f]{4}$", RegexOptions.CultureInvariant)]
    public static partial Regex RunIdPattern();

    [GeneratedRegex("^[0-9]{12}$", RegexOptions.CultureInvariant)]
    public static partial Regex AccountIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePattern();

    [GeneratedRegex("^[A-Za-z0-9._:/#-]{3,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationReferencePattern();

    /// <summary>Offline validation (H-03 stage 1). Messages name fields, never values.</summary>
    public static IReadOnlyList<string> Validate(RemoteRunConfiguration config)
    {
        var problems = new List<string>();
        if (config.SchemaVersion != SupportedSchemaVersion)
        {
            problems.Add("run configuration schemaVersion is not supported");
        }

        if (!RunIdPattern().IsMatch(config.RunId))
        {
            problems.Add("runId has an invalid format");
        }

        if (!AccountIdPattern().IsMatch(config.ExpectedAccountId))
        {
            problems.Add("expectedAccountId must be 12 digits");
        }

        if (!ProfilePattern().IsMatch(config.OperatorProfile))
        {
            problems.Add("operatorProfile has an invalid format");
        }

        if (config.Region != HarnessConstants.Region)
        {
            problems.Add("region must be eu-central-1");
        }

        if (config.Phase != HarnessConstants.Phase)
        {
            problems.Add("phase must be phase-1");
        }

        if (!AuthorizationReferencePattern().IsMatch(config.AuthorizationReference))
        {
            problems.Add("authorizationReference is missing or has an invalid format");
        }

        if (string.IsNullOrWhiteSpace(config.ManifestPath))
        {
            problems.Add("manifestPath is required");
        }

        if (config.CaseScope.Count == 0)
        {
            problems.Add("caseScope must name at least one case");
        }
        else if (config.CaseScope.Distinct(StringComparer.Ordinal).Count() != config.CaseScope.Count)
        {
            problems.Add("caseScope contains duplicates");
        }

        if (string.IsNullOrWhiteSpace(config.RunDirectory) || !Path.IsPathFullyQualified(config.RunDirectory)
            || config.RunDirectory.Split('/', '\\').Any(part => part is ".." or "."))
        {
            problems.Add("runDirectory must be an absolute path without relative segments");
        }

        if (config.RunKind is not (RunKinds.FullPhase1 or RunKinds.Characterization))
        {
            problems.Add("runKind must be full-phase1 or characterization");
        }

        if (config.SelectedMechanismSets.Distinct(StringComparer.Ordinal).Count() != config.SelectedMechanismSets.Count)
        {
            problems.Add("selectedMechanismSets contains duplicates");
        }

        problems.AddRange(config.Limits.Violations(RunLimits.ApprovedPhase1Maxima));
        return problems;
    }
}
