using System.Text.RegularExpressions;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;

namespace DocRelay.Spikes.StorageRemote.Manifest;

/// <summary>Offline manifest validation (execution preflight X-00). Messages name fields and logical names
/// only; they never echo account ids, ARNs or bucket names.</summary>
public static partial class ManifestValidator
{
    public const int SupportedSchemaVersion = 1;

    public static readonly IReadOnlySet<string> RequiredBuckets = new HashSet<string>(StringComparer.Ordinal) { "STG", "CLN", "EXP" };

    public static readonly IReadOnlySet<string> RequiredKeys =
        new HashSet<string>(StringComparer.Ordinal) { "K-STG", "K-CLN", "K-EXP", "K-DEC" };

    private static readonly IReadOnlyDictionary<string, string> BucketKey = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["STG"] = "K-STG",
        ["CLN"] = "K-CLN",
        ["EXP"] = "K-EXP",
    };

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex HashPattern();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNamePattern();

    public static IReadOnlyList<string> Validate(ResourceManifest manifest, RemoteRunConfiguration config, DateTimeOffset now)
    {
        var problems = new List<string>();
        if (manifest.SchemaVersion != SupportedSchemaVersion)
        {
            problems.Add("manifest schemaVersion is not supported");
        }

        if (manifest.RunId != config.RunId)
        {
            problems.Add("manifest runId does not match the run configuration");
        }

        if (manifest.AccountId != config.ExpectedAccountId)
        {
            problems.Add("manifest account does not match the expected account");
        }

        if (manifest.Region != HarnessConstants.Region)
        {
            problems.Add("manifest region must be eu-central-1");
        }

        if (manifest.Phase != HarnessConstants.Phase)
        {
            problems.Add("manifest phase must be phase-1");
        }

        if (manifest.AuthorizationReference != config.AuthorizationReference)
        {
            problems.Add("manifest authorizationReference does not match the run configuration");
        }

        ValidateWindow(manifest, now, problems);
        ValidateGovernance(manifest, problems);
        ValidateScope(manifest, config, problems);
        ValidateBuckets(manifest, problems);
        ValidateKeys(manifest, problems);
        ValidateRoles(manifest, problems);

        problems.AddRange(manifest.Limits.Violations(RunLimits.ApprovedPhase1Maxima).Select(p => "manifest " + p));
        if (config.Limits.Violations(manifest.Limits).Count > 0)
        {
            problems.Add("run configuration limits exceed the manifest limits");
        }

        return problems;
    }

    private static void ValidateWindow(ResourceManifest manifest, DateTimeOffset now, List<string> problems)
    {
        var window = manifest.Window;
        if (window.NotAfter <= window.NotBefore)
        {
            problems.Add("manifest window is empty");
        }
        else if (window.NotAfter - window.NotBefore > TimeSpan.FromHours(48))
        {
            problems.Add("manifest window exceeds the 48-hour resource lifetime");
        }

        if (now < window.NotBefore || now >= window.NotAfter)
        {
            problems.Add("current time is outside the authorized run window");
        }

        if (manifest.LastSetupChange > now)
        {
            problems.Add("lastSetupChange is in the future");
        }
    }

    private static void ValidateGovernance(ResourceManifest manifest, List<string> problems)
    {
        var g = manifest.Governance;
        if (g.AnalyzerStatus != "ACTIVE")
        {
            problems.Add("governance: analyzer is not ACTIVE (pending results are not proof)");
        }

        if (g.ActiveExternalFindings != 0)
        {
            problems.Add("governance: active external-access findings exist");
        }

        if (!g.AllRunResourcesAnalyzed)
        {
            problems.Add("governance: not every run resource has an analyzed result");
        }

        if (g.AnalyzedAt <= manifest.LastSetupChange)
        {
            problems.Add("governance: the G-09 record is not newer than the last setup change");
        }
    }

    private static void ValidateScope(ResourceManifest manifest, RemoteRunConfiguration config, List<string> problems)
    {
        if (manifest.AuthorizedCaseIds.Distinct(StringComparer.Ordinal).Count() != manifest.AuthorizedCaseIds.Count)
        {
            problems.Add("manifest authorizedCaseIds contains duplicates");
        }

        var authorized = manifest.AuthorizedCaseIds.ToHashSet(StringComparer.Ordinal);
        var outside = config.CaseScope.Count(id => !authorized.Contains(id));
        if (outside > 0)
        {
            problems.Add($"run configuration caseScope contains {outside} case(s) outside the manifest authorization");
        }
    }

    private static void ValidateBuckets(ResourceManifest manifest, List<string> problems)
    {
        var prefix = $"drtest-{manifest.RunId}-";
        var seenLogical = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bucket in manifest.Buckets)
        {
            if (!RequiredBuckets.Contains(bucket.LogicalName))
            {
                problems.Add("manifest contains an unexpected bucket entry");
                continue;
            }

            if (!seenLogical.Add(bucket.LogicalName) || !seenNames.Add(bucket.Name))
            {
                problems.Add($"manifest bucket {bucket.LogicalName} is duplicated");
            }

            if (!bucket.Name.StartsWith(prefix, StringComparison.Ordinal) || !BucketNamePattern().IsMatch(bucket.Name))
            {
                problems.Add($"manifest bucket {bucket.LogicalName} name is outside the run scope");
            }

            if (bucket.KmsKeyLogicalName != BucketKey[bucket.LogicalName])
            {
                problems.Add($"manifest bucket {bucket.LogicalName} names the wrong KMS key");
            }

            ValidateTags(bucket.Tags, manifest.RunId, $"bucket {bucket.LogicalName}", problems);
            var h = bucket.ConfigurationHashes;
            var cors = h.Cors;
            var mustHaveCors = bucket.LogicalName == "STG";
            if (mustHaveCors != (cors is not null))
            {
                problems.Add($"manifest bucket {bucket.LogicalName} CORS expectation is wrong (CORS only on staging)");
            }

            foreach (var hash in new[] { h.Policy, h.Lifecycle, h.Encryption, h.PublicAccessBlock, h.OwnershipControls, cors ?? new string('0', 64) })
            {
                if (!HashPattern().IsMatch(hash))
                {
                    problems.Add($"manifest bucket {bucket.LogicalName} has an invalid configuration hash");
                    break;
                }
            }
        }

        foreach (var missing in RequiredBuckets.Except(seenLogical, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            problems.Add($"manifest is missing bucket {missing}");
        }
    }

    private static void ValidateKeys(ResourceManifest manifest, List<string> problems)
    {
        var arnPrefix = $"arn:aws:kms:{HarnessConstants.Region}:{manifest.AccountId}:key/";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var seenArns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in manifest.Keys)
        {
            if (!RequiredKeys.Contains(key.LogicalName))
            {
                problems.Add("manifest contains an unexpected key entry");
                continue;
            }

            if (!seen.Add(key.LogicalName) || !seenArns.Add(key.Arn))
            {
                problems.Add($"manifest key {key.LogicalName} is duplicated");
            }

            if (!key.Arn.StartsWith(arnPrefix, StringComparison.Ordinal) || !KeyIdPattern().IsMatch(key.Arn[arnPrefix.Length..]))
            {
                problems.Add($"manifest key {key.LogicalName} ARN is outside the account or Region");
            }

            if (!HashPattern().IsMatch(key.KeyPolicyHash))
            {
                problems.Add($"manifest key {key.LogicalName} has an invalid policy hash");
            }

            ValidateTags(key.Tags, manifest.RunId, $"key {key.LogicalName}", problems);
        }

        foreach (var missing in RequiredKeys.Except(seen, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            problems.Add($"manifest is missing key {missing}");
        }
    }

    private static void ValidateRoles(ResourceManifest manifest, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in manifest.Roles)
        {
            if (!RoleAliases.TryParse(role.Alias, out var alias))
            {
                problems.Add("manifest contains an unexpected role entry");
                continue;
            }

            if (!seen.Add(role.Alias))
            {
                problems.Add($"manifest role {role.Alias} is duplicated");
            }

            var expectedArn = $"arn:aws:iam::{manifest.AccountId}:role/drtest/{RoleAliases.RoleName(alias)}";
            if (!string.Equals(role.Arn, expectedArn, StringComparison.Ordinal))
            {
                problems.Add($"manifest role {role.Alias} ARN is outside the account or /drtest/ path");
            }

            if (role.PermissionsBoundaryName != HarnessConstants.BoundaryPolicyName)
            {
                problems.Add($"manifest role {role.Alias} does not carry drtest-boundary");
            }

            if (!HashPattern().IsMatch(role.TrustPolicyHash)
                || role.AttachedPolicyHashes.Concat(role.InlinePolicyHashes).Any(h => !HashPattern().IsMatch(h))
                || role.AttachedPolicyHashes.Count + role.InlinePolicyHashes.Count == 0)
            {
                problems.Add($"manifest role {role.Alias} has missing or invalid policy hashes");
            }
        }

        foreach (var missing in RoleAliases.All.Select(RoleAliases.Name).Except(seen, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            problems.Add($"manifest is missing role {missing}");
        }
    }

    private static void ValidateTags(IReadOnlyDictionary<string, string> tags, string runId, string what, List<string> problems)
    {
        if (!tags.TryGetValue(HarnessConstants.RunIdTagKey, out var run) || run != runId)
        {
            problems.Add($"manifest {what} lacks the run-id tag for this run");
        }

        if (!tags.TryGetValue(HarnessConstants.PurposeTagKey, out var purpose) || purpose != HarnessConstants.PurposeTagValue)
        {
            problems.Add($"manifest {what} lacks the purpose tag");
        }
    }
}
