using System.Net;
using DocRelay.Spikes.StorageRemote.Configuration;

namespace DocRelay.Spikes.StorageRemote.Security;

/// <summary>
/// H-04/H-05: rejects every way a run could be redirected away from the AWS regional endpoints or use a
/// credential source other than the operator's Identity Center profile. Reports variable NAMES only.
/// </summary>
public static class TargetValidator
{
    /// <summary>Variables that must be absent (non-empty values are violations). Static and environment
    /// credentials, credential-file overrides, container/web-identity/IMDS sources, endpoint and CA overrides, and
    /// proxies that could redirect signed traffic.</summary>
    public static readonly IReadOnlyList<string> ForbiddenVariables =
    [
        "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_SECURITY_TOKEN",
        "AWS_CONFIG_FILE", "AWS_SHARED_CREDENTIALS_FILE",
        "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_ARN", "AWS_ROLE_SESSION_NAME",
        "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI", "AWS_CONTAINER_CREDENTIALS_FULL_URI", "AWS_CONTAINER_AUTHORIZATION_TOKEN",
        "AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE", "AWS_EC2_METADATA_SERVICE_ENDPOINT", "AWS_EC2_METADATA_SERVICE_ENDPOINT_MODE",
        "AWS_CA_BUNDLE", "AWS_USE_FIPS_ENDPOINT", "AWS_USE_DUALSTACK_ENDPOINT", "AWS_S3_US_EAST_1_REGIONAL_ENDPOINT",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "SSLKEYLOGFILE", "NO_PROXY", "no_proxy",
        "AWS_S3_USE_ARN_REGION", "AWS_S3_DISABLE_MULTIREGION_ACCESS_POINTS", "AWS_DEFAULTS_MODE",
    ];

    /// <summary>Any variable starting with these prefixes is an endpoint override (for example
    /// AWS_ENDPOINT_URL_S3).</summary>
    public static readonly IReadOnlyList<string> ForbiddenPrefixes = ["AWS_ENDPOINT_URL"];

    /// <summary>Execution contexts in which remote runs are never authorized.</summary>
    public static readonly IReadOnlyList<string> CiIndicators =
        ["CI", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI", "JENKINS_URL", "BUILDKITE", "TEAMCITY_VERSION", "CODEBUILD_BUILD_ID"];

    public static IReadOnlyList<string> CheckEnvironment(IEnvironmentSource env, string approvedProfile)
    {
        var problems = new List<string>();
        foreach (var name in ForbiddenVariables)
        {
            if (!string.IsNullOrEmpty(env.Get(name)))
            {
                problems.Add($"forbidden variable is set: {name}");
            }
        }

        foreach (var name in env.Names())
        {
            if (ForbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrEmpty(env.Get(name)))
            {
                problems.Add($"endpoint override variable is set: {name}");
            }
        }

        foreach (var name in CiIndicators)
        {
            if (!string.IsNullOrEmpty(env.Get(name)))
            {
                problems.Add($"unauthorized execution context: {name} is set");
            }
        }

        var profile = env.Get("AWS_PROFILE");
        if (!string.IsNullOrEmpty(profile) && !string.Equals(profile, approvedProfile, StringComparison.Ordinal))
        {
            problems.Add("AWS_PROFILE names a profile other than the approved operator profile");
        }

        foreach (var regionVariable in new[] { "AWS_REGION", "AWS_DEFAULT_REGION" })
        {
            var value = env.Get(regionVariable);
            if (!string.IsNullOrEmpty(value) && value != HarnessConstants.Region)
            {
                problems.Add($"{regionVariable} conflicts with the pinned Region");
            }
        }

        return problems;
    }

    /// <summary>The only acceptable endpoint configuration is "none": the SDK derives the AWS regional endpoint
    /// from the pinned Region. Any explicit endpoint, for any reason, is rejected (HTTP, loopback, private
    /// addresses, SeaweedFS-style hosts, custom domains).</summary>
    public static IReadOnlyList<string> CheckEndpointOverride(Uri? explicitEndpoint)
    {
        if (explicitEndpoint is null)
        {
            return [];
        }

        var problems = new List<string> { "an explicit service endpoint is configured; remote runs use only the AWS regional endpoint" };
        if (explicitEndpoint.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add("endpoint is not HTTPS");
        }

        if (explicitEndpoint.IsLoopback || IsPrivate(explicitEndpoint.Host))
        {
            problems.Add("endpoint is loopback or private");
        }

        return problems;
    }

    /// <summary>A grant or request URL must be HTTPS on an AWS S3 host in the pinned Region.</summary>
    public static bool IsAllowedS3RequestUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback || IsPrivate(uri.Host) || !uri.IsDefaultPort)
        {
            return false;
        }

        var host = uri.Host;
        return host.EndsWith($".s3.{HarnessConstants.Region}.amazonaws.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, $"s3.{HarnessConstants.Region}.amazonaws.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrivate(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal)
        {
            return true;
        }

        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || b[0] == 127 || b[0] == 0);
    }
}
