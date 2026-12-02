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
    RunLimits Limits);

public static partial class RunConfigurationValidator
{
    public const int SupportedSchemaVersion = 1;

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

        problems.AddRange(config.Limits.Violations(RunLimits.ApprovedPhase1Maxima));
        return problems;
    }
}
