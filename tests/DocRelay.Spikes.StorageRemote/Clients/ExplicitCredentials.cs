using Amazon.Runtime;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// Every AWS SDK client in the harness is built with explicit credentials. A null <see cref="AWSCredentials"/> would
/// make the SDK fall back to its default credential chain (environment variables, the shared profile files, the SSO
/// cache, instance metadata); the harness never allows that (D01 credential containment,
/// docs/evidence/D01-REMOTE-TEST-HARNESS.md §16).
/// </summary>
public static class ExplicitCredentials
{
    public static AWSCredentials Require(AWSCredentials? credentials) =>
        credentials ?? throw new InvalidOperationException(
            "An AWS client needs explicit credentials; the harness never falls back to the SDK default credential chain.");
}
