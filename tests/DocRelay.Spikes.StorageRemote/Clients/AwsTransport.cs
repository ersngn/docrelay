using Amazon;
using Amazon.Runtime;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// The single place where every AWS SDK client of the harness gets its configuration (S3, S3 Control, STS, IAM,
/// KMS, tagging, Access Analyzer):
/// <list type="bullet">
/// <item>Region pinned in code (eu-central-1); FIPS and dualstack off; configured endpoint URLs ignored;</item>
/// <item>no SDK retries (every attempt is budgeted by the harness); HTTPS only; SDK logging off;</item>
/// <item>a no-proxy, no-redirect HTTP client with default TLS validation.</item>
/// </list>
/// <see cref="Production"/> uses the real network transport and is counted in <see cref="ProductionClients"/>;
/// offline tests use <see cref="ForTests"/> with an in-memory handler, which never reaches the network.
/// </summary>
public sealed class AwsTransport
{
    private static int _productionClients;
    private readonly HttpMessageHandler? _testHandler;

    private AwsTransport(HttpMessageHandler? testHandler) => _testHandler = testHandler;

    public static AwsTransport Production { get; } = new(null);

    /// <summary>SDK clients configured with the real network transport in this process. Offline tests and every
    /// normal CI invocation must leave it at 0.</summary>
    public static int ProductionClients => Volatile.Read(ref _productionClients);

    public bool IsProduction => _testHandler is null;

    /// <summary>OFFLINE TESTS ONLY: every request goes to the given in-memory handler.</summary>
    internal static AwsTransport ForTests(HttpMessageHandler handler) => new(handler ?? throw new ArgumentNullException(nameof(handler)));

    internal TConfig Configure<TConfig>(TConfig config)
        where TConfig : ClientConfig
    {
        config.RegionEndpoint = RegionEndpoint.EUCentral1;
        config.MaxErrorRetry = 0;
        config.UseHttp = false;
        config.IgnoreConfiguredEndpointUrls = true;
        config.UseFIPSEndpoint = false;
        config.UseDualstackEndpoint = false;
        config.Timeout = TimeSpan.FromMinutes(3);
        config.DisableLogging = true;
        config.HttpClientFactory = _testHandler is null ? new NoProxyHttpClientFactory() : new HandlerHttpClientFactory(_testHandler);
        if (_testHandler is null)
        {
            Interlocked.Increment(ref _productionClients);
        }

        return config;
    }

    /// <summary>No proxy (system or environment), no cookies, no redirects, default TLS validation.</summary>
    private sealed class NoProxyHttpClientFactory : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
            new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
    }

    private sealed class HandlerHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;
    }
}
