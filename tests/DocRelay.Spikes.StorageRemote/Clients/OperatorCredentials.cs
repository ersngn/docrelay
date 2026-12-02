using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>Where the SDK reads the operator's shared profile files from.</summary>
public interface IProfileStoreLocation
{
    /// <summary>The SDK profile source. Only <see cref="SyntheticProfileStoreLocation"/> exists: there is NO
    /// location for the workstation's default shared files (credential containment, evidence §16; the remote entry
    /// point's credentials are blocked in <c>AdapterEnvironment.Production</c>).</summary>
    ICredentialProfileSource Open();
}

/// <summary>
/// OFFLINE TESTS ONLY: profiles from a synthetic credentials file and its sibling <c>config</c>. The path must be a
/// fully qualified file inside the system temporary directory (where the offline tests create their synthetic
/// files). Anything else, including the default <c>~/.aws</c> location, is refused when the location is created,
/// before any file is opened.
/// </summary>
public sealed class SyntheticProfileStoreLocation : IProfileStoreLocation
{
    private readonly string _credentialsFilePath;

    public SyntheticProfileStoreLocation(string credentialsFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialsFilePath);
        if (!Path.IsPathFullyQualified(credentialsFilePath))
        {
            throw new ArgumentException("A synthetic profile location must be a fully qualified path.", nameof(credentialsFilePath));
        }

        var full = Path.GetFullPath(credentialsFilePath);
        if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.Ordinal))
        {
            throw new ArgumentException("A synthetic profile location must be inside the temporary directory.", nameof(credentialsFilePath));
        }

        _credentialsFilePath = full;
    }

    public ICredentialProfileSource Open() => new SharedCredentialsFile(_credentialsFilePath);
}

public sealed record OperatorCredentialResult(AWSCredentials? Credentials, string Reason);

/// <summary>
/// REVIEWED, NOT CONNECTED: the remote entry point never constructs this resolver (its production credentials are
/// blocked; evidence §16). It is exercised only by offline tests over synthetic profile files, until a separately
/// authorized credential architecture is accepted.
/// <para>Resolves the operator's IAM Identity Center session for the approved profile with the official SDK credential
/// classes only (<see cref="AWSCredentialsFactory"/> → <c>SSOAWSCredentials</c>). The harness never parses
/// tokens, never reads the SSO cache itself, never signs requests itself and never starts an interactive login
/// (the operator signs in beforehand, outside the harness).
/// <list type="bullet">
/// <item>The profile must be exactly the run configuration's operator profile.</item>
/// <item>It must be an Identity Center profile for the expected account and the <c>DrSandboxTestRunner</c>
/// permission set; static keys, credential processes, role chaining and web identity are refused.</item>
/// <item>Its Region, if set, and the SSO Region must be eu-central-1.</item>
/// </list>
/// Resolution is lazy: no request is made here.</para>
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
