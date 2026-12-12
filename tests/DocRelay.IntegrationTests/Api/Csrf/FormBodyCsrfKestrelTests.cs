using System.Diagnostics;
using System.Net;
using System.Text;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Api.Csrf.FormBodyCsrfKit;

namespace DocRelay.IntegrationTests.Api.Csrf;

/// <summary>
/// SEC-CSRF-01 K1: the production pipeline and routes on real Kestrel (loopback only). TLS terminates at a trusted proxy in
/// this shape: the test client is that proxy (<c>Api:ForwardedHeaders:KnownProxies</c> = loopback) and sends
/// <c>X-Forwarded-Proto: https</c>. Bodies are synthetic, bounded and local.
/// </summary>
public sealed class FormBodyCsrfKestrelTests : IAsyncLifetime
{
    private WebApplication? _app;
    private string _keys = "";
    private Uri _base = null!;

    public async ValueTask InitializeAsync()
    {
        _keys = Directory.CreateTempSubdirectory("docrelay-sec-csrf-01-kestrel-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ApplicationName = typeof(ApiEntryPoint).Assembly.GetName().Name,
        });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{CsrfOptions.SectionName}:AllowedOrigins:0"] = TestApiHost.PortalOrigin,
            [$"ConnectionStrings:{BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] =
                "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app;Timeout=1",
            [$"{ApiDataProtectionOptions.SectionName}:KeyDirectory"] = _keys,
            [$"{ApiDataProtectionOptions.SectionName}:GenerateKeys"] = "true",
            [$"{ApiPipeline.ForwardedHeadersSection}:KnownProxies:0"] = "127.0.0.1",
        });
        ApiHost.ConfigureServices(builder);
        Compose(builder.Services);
        _app = ApiHost.Build(builder, ApiModuleCatalog.Endpoints);
        await _app.StartAsync(Ct);
        AssertConfiguration(_app.Services);
        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
                        ?? throw new InvalidOperationException("Kestrel exposes no server addresses.");
        _base = new Uri(addresses.Addresses.Single());
    }

    private WebApplication App => _app ?? throw new InvalidOperationException("The host did not start.");

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) // null when InitializeAsync failed before Build; its own exception is the one to report
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (Directory.Exists(_keys))
        {
            Directory.Delete(_keys, recursive: true);
        }
    }

    /// <summary>Six values of about 4 MiB (each under the form value limit), about 25 MB in all.</summary>
    private static CountingBody Large(bool chunked = false, int values = 6) =>
        new("application/x-www-form-urlencoded",
        [
            ([.. Encoding.ASCII.GetBytes("k="), .. Enumerable.Repeat((byte)'v', 4_190_000), (byte)'&'], values),
            (Encoding.ASCII.GetBytes("end=1"), 1),
        ], chunked);

    public static TheoryData<string> Cases() => ["25 MB with Content-Length", "25 MB chunked", "40 MB declared length"];

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task K1_kestrel_rejects_an_anonymous_form_without_parsing_it(string name)
    {
        var body = name switch
        {
            "25 MB with Content-Length" => Large(),
            "25 MB chunked" => Large(chunked: true),
            "40 MB declared length" => Large(values: 10), // 41.9 MB declared and sent; above Kestrel's 30 MB MaxRequestBodySize
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
        var id = Guid.NewGuid().ToString("N");
        using var handler = new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = _base, Timeout = TimeSpan.FromSeconds(60) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register") { Content = body };
        request.Headers.Add("Origin", TestApiHost.PortalOrigin);
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", NextPeer());
        request.Headers.Add(ProbeHeader, id);

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var clock = Stopwatch.StartNew();
        HttpStatusCode status;
        string? transportError = null;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
            status = response.StatusCode;
        }
        catch (HttpRequestException e)
        {
            // The server answered and closed the connection while the client was still uploading (its own limits).
            status = 0;
            transportError = e.GetType().Name + "/" + e.HttpRequestError;
        }

        var elapsed = clock.Elapsed;
        var server = await App.Services.GetRequiredService<FormReadRecorder>().WaitAsync(id);
        var consumed = await body.ConsumedAsync();
        var allocatedDelta = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var line = $"SEC-CSRF-01 K1 {(FormBodyCsrfControl.Current ?? "default")} {name}: server {server.Status}, client {(int)status} {transportError}, " +
                   $"formRead {server.FormRead}, " +
                   $"elapsed {elapsed.TotalMilliseconds:F0} ms; client wrote {consumed} of {body.Length} bytes; process allocations {allocatedDelta} bytes";
        TestContext.Current.SendDiagnosticMessage(line);
        TestContext.Current.TestOutputHelper?.WriteLine(line);

        // The server's answer is the criterion. The client may not see it: once the server has answered, Kestrel drains the
        // unread body only within its own limits and otherwise closes the connection, which the uploading client reports
        // as a transport error.
        Assert.Equal(StatusCodes.Status403Forbidden, server.Status);
        Assert.True(status == HttpStatusCode.Forbidden || transportError is not null, $"client saw {(int)status}");
        Assert.False(server.FormRead, "the application read the form");
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"rejection took {elapsed}");
    }
}
