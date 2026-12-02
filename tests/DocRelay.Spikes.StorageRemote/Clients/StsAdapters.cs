using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Manifest;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>X-01: STS GetCallerIdentity with the operator's Identity Center session (H2). The preflight compares
/// the returned account and permission-set ARN with the manifest; this adapter only fetches them.</summary>
public sealed class StsIdentityVerifier(AWSCredentials operatorCredentials, ControlPlane control, AwsTransport transport) : IIdentityVerifier
{
    public async Task<IdentityResult> GetCallerIdentityAsync(CancellationToken ct)
    {
        using var client = new AmazonSecurityTokenServiceClient(ExplicitCredentials.Require(operatorCredentials), transport.Configure(new AmazonSecurityTokenServiceConfig()));
        var result = await control.CallAsync(false, t => client.GetCallerIdentityAsync(new GetCallerIdentityRequest(), t), ct);
        if (!result.Succeeded || string.IsNullOrEmpty(result.Value!.Account) || string.IsNullOrEmpty(result.Value.Arn))
        {
            return new IdentityResult(false, $"GetCallerIdentity did not succeed ({result.Response.Kind} {result.Response.ErrorCode})", null);
        }

        return new IdentityResult(false, "caller identity read", new CallerIdentity(result.Value.Account, result.Value.Arn));
    }
}

/// <summary>
/// Role sessions for the Phase 1 roles by STS AssumeRole from the operator session (H2):
/// <list type="bullet">
/// <item>the role ARN comes ONLY from the manifest entry of that alias and must be
/// <c>arn:aws:iam::&lt;account&gt;:role/drtest/&lt;role name&gt;</c>; a missing or different entry is BLOCKED,
/// never replaced by another role;</item>
/// <item>sessions are short-lived (15–60 minutes) and named <c>drtest-&lt;RUN_ID&gt;-&lt;alias&gt;</c>;</item>
/// <item>an optional session policy (which can only narrow the role) must be a JSON policy of at most 2,048
/// characters with Allow statements only;</item>
/// <item>the response is verified: the assumed-role ARN must be exactly that role and session in the manifest
/// account, and the expiry must be in the future and no later than requested.</item>
/// </list>
/// The credentials are the SDK's <see cref="SessionAWSCredentials"/>; they are never logged or persisted.
/// </summary>
public sealed partial class StsRoleCredentialSource(
    AWSCredentials operatorCredentials, ResourceManifest manifest, string runId, ControlPlane control, AwsTransport transport, IClock clock)
    : IRoleCredentialSource
{
    public static readonly TimeSpan MinimumDuration = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromHours(1);
    public const int MaxSessionPolicyLength = 2048;

    [GeneratedRegex("^[A-Za-z0-9+=,.@-]{2,64}$")]
    private static partial Regex SessionNamePattern();

    public async Task<RoleSessionResult> AssumeAsync(RoleAlias role, string? sessionPolicyJson, TimeSpan duration, CancellationToken ct)
    {
        if (duration < MinimumDuration || duration > MaximumDuration)
        {
            return new(true, "session duration outside 15–60 minutes", null);
        }

        var alias = RoleAliases.Name(role);
        var entry = manifest.Roles.Where(r => r.Alias == alias).ToList();
        var expectedArn = $"arn:aws:iam::{manifest.AccountId}:role/drtest/{RoleAliases.RoleName(role)}";
        if (entry.Count != 1 || !string.Equals(entry[0].Arn, expectedArn, StringComparison.Ordinal))
        {
            return new(true, $"role {alias} is not exactly one manifest entry with the expected ARN (no fallback)", null);
        }

        if (sessionPolicyJson is not null && ValidateSessionPolicy(sessionPolicyJson) is { } policyProblem)
        {
            return new(true, policyProblem, null);
        }

        var sessionName = $"drtest-{runId}-{alias}";
        if (!SessionNamePattern().IsMatch(sessionName))
        {
            return new(true, "invalid session name", null);
        }

        using var client = new AmazonSecurityTokenServiceClient(ExplicitCredentials.Require(operatorCredentials), transport.Configure(new AmazonSecurityTokenServiceConfig()));
        var request = new AssumeRoleRequest
        {
            RoleArn = expectedArn,
            RoleSessionName = sessionName,
            DurationSeconds = (int)duration.TotalSeconds,
            Policy = sessionPolicyJson,
        };
        var requestedAt = clock.UtcNow;
        var result = await control.CallAsync(false, t => client.AssumeRoleAsync(request, t), ct);
        if (!result.Succeeded)
        {
            return new(true, $"AssumeRole for {alias} did not succeed ({result.Response.Kind} {result.Response.ErrorCode})", null);
        }

        var response = result.Value!;
        var c = response.Credentials;
        var expectedSessionArn = $"arn:aws:sts::{manifest.AccountId}:assumed-role/{RoleAliases.RoleName(role)}/{sessionName}";
        if (c is null || string.IsNullOrEmpty(c.AccessKeyId) || string.IsNullOrEmpty(c.SecretAccessKey) || string.IsNullOrEmpty(c.SessionToken))
        {
            return new(true, $"AssumeRole for {alias} returned no complete credentials", null);
        }

        if (!string.Equals(response.AssumedRoleUser?.Arn, expectedSessionArn, StringComparison.Ordinal))
        {
            return new(true, $"AssumeRole for {alias} returned a different principal: refused", null);
        }

        if (c.Expiration is not { } expiration)
        {
            return new(true, $"AssumeRole for {alias} returned no expiry: refused", null);
        }

        var expires = new DateTimeOffset(DateTime.SpecifyKind(expiration, DateTimeKind.Utc));
        if (expires <= clock.UtcNow || expires > requestedAt + duration + TimeSpan.FromMinutes(5))
        {
            return new(true, $"AssumeRole for {alias} returned an expiry outside the requested window: refused", null);
        }

        return new(false, $"session for {alias} created", new SessionAWSCredentials(c.AccessKeyId, c.SecretAccessKey, c.SessionToken), expires);
    }

    /// <summary>Null if acceptable; otherwise a safe reason.</summary>
    public static string? ValidateSessionPolicy(string json)
    {
        if (json.Length > MaxSessionPolicyLength)
        {
            return "session policy longer than 2,048 characters";
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Version", out var version) || version.GetString() != "2012-10-17"
                || !root.TryGetProperty("Statement", out var statements) || statements.ValueKind != JsonValueKind.Array || statements.GetArrayLength() == 0)
            {
                return "session policy must have Version 2012-10-17 and a non-empty Statement array";
            }

            foreach (var statement in statements.EnumerateArray())
            {
                if (!statement.TryGetProperty("Effect", out var effect) || effect.GetString() != "Allow")
                {
                    return "session policies may only contain Allow statements";
                }
            }
        }
        catch (JsonException)
        {
            return "session policy is not valid JSON";
        }

        return null;
    }
}
