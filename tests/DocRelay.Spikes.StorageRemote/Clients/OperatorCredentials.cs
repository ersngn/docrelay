using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>Where the SDK reads the operator's shared profile files from.</summary>
public interface IProfileStoreLocation
{
    /// <summary>The SDK profile source. Production: the SDK default shared files of the operator account (the
    /// gate refuses <c>AWS_CONFIG_FILE</c> / <c>AWS_SHARED_CREDENTIALS_FILE</c> overrides). Offline tests: a
    /// synthetic directory, never the real workstation files.</summary>
    ICredentialProfileSource Open();
}

public sealed class DefaultProfileStoreLocation : IProfileStoreLocation
{
    public ICredentialProfileSource Open() => new SharedCredentialsFile();
}

/// <summary>OFFLINE TESTS ONLY: profiles from a synthetic credentials file and its sibling <c>config</c>.</summary>
public sealed class SyntheticProfileStoreLocation(string credentialsFilePath) : IProfileStoreLocation
{
    public ICredentialProfileSource Open() => new SharedCredentialsFile(credentialsFilePath);
}

public sealed record OperatorCredentialResult(AWSCredentials? Credentials, string Reason);

/// <summary>
/// Resolves the operator's IAM Identity Center session for the approved profile with the official SDK credential
/// classes only (<see cref="AWSCredentialsFactory"/> → <c>SSOAWSCredentials</c>). The harness never parses
/// tokens, never reads the SSO cache itself, never signs requests itself and never starts an interactive login
/// (the operator signs in beforehand, outside the harness).
/// <list type="bullet">
/// <item>The profile must be exactly the run configuration's operator profile.</item>
/// <item>It must be an Identity Center profile for the expected account and the <c>DrSandboxTestRunner</c>
/// permission set; static keys, credential processes, role chaining and web identity are refused.</item>
/// <item>Its Region, if set, and the SSO Region must be eu-central-1.</item>
/// </list>
/// Resolution is lazy: no request is made here. The first request (X-01) goes through <see cref="ControlPlane"/>.
/// </summary>
public sealed class OperatorCredentialResolver(IProfileStoreLocation location)
{
    public const string PermissionSetName = "DrSandboxTestRunner";

    public OperatorCredentialResult Resolve(string profileName, string expectedAccountId)
    {
        ICredentialProfileSource store;
        try
        {
            store = location.Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or AmazonClientException)
        {
            return new(null, "operator profile files could not be opened (details withheld)");
        }

        if (!store.TryGetProfile(profileName, out var profile))
        {
            return new(null, "the approved operator profile does not exist");
        }

        var o = profile.Options;
        if (!string.IsNullOrEmpty(o.AccessKey) || !string.IsNullOrEmpty(o.SecretKey) || !string.IsNullOrEmpty(o.Token))
        {
            return new(null, "the operator profile holds static credentials: refused");
        }

        if (!string.IsNullOrEmpty(o.CredentialProcess) || !string.IsNullOrEmpty(o.RoleArn) || !string.IsNullOrEmpty(o.SourceProfile)
            || !string.IsNullOrEmpty(o.WebIdentityTokenFile) || !string.IsNullOrEmpty(o.CredentialSource) || !string.IsNullOrEmpty(profile.EndpointUrl))
        {
            return new(null, "the operator profile is not a plain Identity Center profile: refused");
        }

        if (string.IsNullOrEmpty(o.SsoAccountId) || string.IsNullOrEmpty(o.SsoRoleName) || string.IsNullOrEmpty(o.SsoStartUrl))
        {
            return new(null, "the operator profile is not an Identity Center profile");
        }

        if (!string.Equals(o.SsoAccountId, expectedAccountId, StringComparison.Ordinal))
        {
            return new(null, "the operator profile names a different account");
        }

        if (!string.Equals(o.SsoRoleName, PermissionSetName, StringComparison.Ordinal))
        {
            return new(null, "the operator profile names a different permission set");
        }

        if (profile.Region is { } region && region.SystemName != Configuration.HarnessConstants.Region)
        {
            return new(null, "the operator profile Region is not eu-central-1");
        }

        if (!string.Equals(o.SsoRegion, Configuration.HarnessConstants.Region, StringComparison.Ordinal))
        {
            return new(null, "the Identity Center Region is not eu-central-1");
        }

        AWSCredentials credentials;
        try
        {
            credentials = AWSCredentialsFactory.GetAWSCredentials(profile, store);
        }
        catch (Exception ex) when (ex is AmazonClientException or ArgumentException or InvalidOperationException)
        {
            return new(null, "the SDK could not build Identity Center credentials (details withheld)");
        }

        if (credentials is not SSOAWSCredentials sso)
        {
            return new(null, "the SDK did not produce Identity Center credentials: refused");
        }

        // Never an interactive or device-code login from inside the harness.
        sso.Options.SupportsGettingNewToken = false;
        return new(sso, "Identity Center profile accepted (credentials not yet resolved)");
    }
}
