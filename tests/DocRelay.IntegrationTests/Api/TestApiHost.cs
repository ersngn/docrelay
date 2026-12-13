using System.Net.Http.Json;
using System.Text.Json;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.IntegrationTests.Idempotency;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Api;

/// <summary>
/// The production API pipeline (<see cref="ApiHost"/>) on an in-memory TestServer, plus the test-only
/// probe modules (the F03 pipeline probe and the ENT-00 gated probe), test authentication and, optionally,
/// the in-memory idempotency double. HTTPS base address so the CSRF cookie and Origin rules behave as in production.
/// TestServer has no request-body size feature, so a test-only shim emulates Kestrel's (SEC-BOOTSTRAP-01); body-limit
/// enforcement evidence comes from real Kestrel only.
/// </summary>
internal sealed class TestApiHost : IAsyncDisposable
{
    public const string PortalOrigin = "https://portal.docrelay.test";

    /// <summary>
    /// Test-only: the connection's remote address for this request (TestServer has none). Applied by a startup filter
    /// before the production pipeline, so forwarded-header processing and rate limiting see it as a real peer address.
    /// </summary>
    public const string PeerAddressHeader = "X-Test-Peer-Address";

    private readonly WebApplication _app;
    private readonly string? _ownedKeyDirectory;

    private TestApiHost(WebApplication app, string? ownedKeyDirectory)
    {
        _app = app;
        _ownedKeyDirectory = ownedKeyDirectory;
    }

    public IServiceProvider Services => _app.Services;

    public ProbeData Data => _app.Services.GetRequiredService<ProbeData>();

    /// <param name="realAuthentication">
    /// True: the production business session scheme and the production API key ring (from
    /// <c>Api:DataProtection:KeyDirectory</c>; pass one directory to several hosts to share it). False (default): the
    /// header-driven test scheme and an ephemeral key ring, for pipeline and authorization tests that are not
    /// authentication evidence.
    /// </param>
    public static async Task<TestApiHost> StartAsync(bool withIdempotencyDouble = true, IDictionary<string, string?>? settings = null,
        Action<WebApplicationBuilder>? configure = null, string environmentName = "Testing", bool realAuthentication = false,
        Action<IServiceCollection>? afterComposition = null, bool realTenantPersistence = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName,
            ApplicationName = typeof(ApiEntryPoint).Assembly.GetName().Name,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{CsrfOptions.SectionName}:AllowedOrigins:0"] = PortalOrigin,
            // Shipped composition needs a runtime connection string; data sources connect lazily and this host never
            // opens one (the in-memory probe uses a unit-of-work double). Port 1 is unreachable by design.
            [$"ConnectionStrings:{BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] =
                "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app;Timeout=1",
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        // Every host has a usable API key directory (I02, A8.5: without one CSRF and sign-in fail closed). A directory
        // passed in the settings is shared and its generator is the caller's choice; otherwise this host owns a fresh one
        // and, as its only instance, explicitly opts in to generating its keys (generation is off by default).
        string? ownedKeyDirectory = null;
        if (string.IsNullOrEmpty(builder.Configuration[$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"]))
        {
            ownedKeyDirectory = Directory.CreateTempSubdirectory("docrelay-api-keys-").FullName;
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = ownedKeyDirectory,
                [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
            });
        }

        configure?.Invoke(builder);

        ApiHost.ConfigureServices(builder);
        Identity.PasswordHashStatementGuard.Install(builder.Services);
        afterComposition?.Invoke(builder.Services); // fault seams decorate production services after they are registered
        builder.Services.AddSingleton<IStartupFilter, PeerAddressStartupFilter>();
        // TestServer has no request-body size feature; the test-only shim supplies Kestrel's semantics so the production
        // body-limit guard can run here (SEC-BOOTSTRAP-01 §17.6). Not transport evidence: see BodySizeFeatureShim.
        builder.Services.AddSingleton<IStartupFilter, BodyLimit.BodySizeFeatureShimStartupFilter>();

        if (!realAuthentication)
        {
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddAuthentication(TestAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, null);
        }

        builder.Services.AddPipelineProbe();
        Billing.EntitlementProbeRegistration.AddEntitlementProbe(builder.Services); // ENT-00 test-only gated probe
        // T01-T03 test-only representative consumer (T01 design §5.4): never in the production catalog or openapi.yaml.
        DocRelay.Tests.RequirementConsumer.Infrastructure.RequirementConsumerRegistration.AddRequirementConsumerProbe(builder.Services);
        builder.Services.TryAddSingleton(new DocRelay.Tests.RequirementConsumer.Endpoints.ProbeBodyGate(4));
        // The in-memory probe has no database: a unit-of-work double replaces the PostgreSQL one, unless the caller runs real
        // tenant persistence (W01: its settings carry the isolated database's runtime connection string).
        if (!realTenantPersistence)
        {
            builder.Services.Replace(ServiceDescriptor.Scoped<ITenantUnitOfWork, TestTenantUnitOfWork>());
        }
        if (withIdempotencyDouble)
        {
            builder.Services.Replace(ServiceDescriptor.Singleton<IIdempotencyStore>(new InMemoryIdempotencyStore(TimeProvider.System)));
        }

        var app = ApiHost.Build(builder, [.. ApiModuleCatalog.Endpoints, new PipelineProbeEndpoints(), new Billing.EntitlementProbeEndpoints(),
            new DocRelay.Tests.RequirementConsumer.Endpoints.RequirementFieldsProbeEndpoints()]);
        try
        {
            await app.StartAsync();
        }
        catch
        {
            // A host that refuses to start (for example an options validation failure) is still disposed, and its owned key
            // directory deleted, before the failure is reported.
            await app.DisposeAsync();
            if (ownedKeyDirectory is not null && Directory.Exists(ownedKeyDirectory))
            {
                Directory.Delete(ownedKeyDirectory, recursive: true);
            }

            throw;
        }

        return new TestApiHost(app, ownedKeyDirectory);
    }

    public HttpClient CreateClient(string? subject = null, string audience = "business", string? role = null)
    {
        var client = _app.GetTestServer().CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        if (subject is not null)
        {
            client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SubjectHeader, subject);
            client.DefaultRequestHeaders.Add(TestAuthenticationHandler.AudienceHeader, audience);
        }

        if (role is not null)
        {
            client.DefaultRequestHeaders.Add(TestAuthenticationHandler.RoleHeader, role);
        }

        return client;
    }

    /// <summary>A client that passes CSRF like the portal: allowed Origin, antiforgery cookie and header.</summary>
    public async Task<HttpClient> CreateBrowserClientAsync(string? subject = "member-ab", string audience = "business")
    {
        var client = CreateClient(subject, audience);
        using var response = await client.GetAsync(new Uri("/api/v1/probe/csrf", UriKind.Relative));
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfOptions.CookieName + "=", StringComparison.Ordinal));

        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        client.DefaultRequestHeaders.Add(CsrfOptions.HeaderName, token);
        client.DefaultRequestHeaders.Add("Origin", PortalOrigin);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (_ownedKeyDirectory is not null && Directory.Exists(_ownedKeyDirectory))
        {
            Directory.Delete(_ownedKeyDirectory, recursive: true);
        }
    }
}

/// <summary>Sets the test peer address from <see cref="TestApiHost.PeerAddressHeader"/> before the production pipeline.</summary>
internal sealed class PeerAddressStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(static (context, nextMiddleware) =>
        {
            if (context.Request.Headers.TryGetValue(TestApiHost.PeerAddressHeader, out var value)
                && System.Net.IPAddress.TryParse(value.ToString(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
                context.Request.Headers.Remove(TestApiHost.PeerAddressHeader);
            }

            return nextMiddleware(context);
        });
        next(app);
    };
}
