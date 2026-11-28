using System.Net;
using DocRelay.Api;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DocRelay.IntegrationTests;

/// <summary>
/// In-process API host checks. Real-PostgreSQL (Testcontainers) RLS tests start with F02;
/// no database is required here.
/// </summary>
public sealed class ApiHostTests(WebApplicationFactory<ApiEntryPoint> factory) : IClassFixture<WebApplicationFactory<ApiEntryPoint>>
{
    [Fact]
    public async Task Liveness_returns_healthy_without_dependencies()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/api/v1/does-not-exist")]
    public async Task Responses_are_not_cacheable(string path)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.True(response.Headers.CacheControl?.NoStore, $"{path} must send Cache-Control: no-store");
    }

    [Theory]
    [InlineData("localhost", HttpStatusCode.OK)]
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    [InlineData("evil.example", HttpStatusCode.BadRequest)]
    public async Task Host_filtering_accepts_only_configured_hosts(string host, HttpStatusCode expected)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/health/live", UriKind.Relative));
        request.Headers.Host = host;

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_api_route_is_not_found()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/api/v1/workspaces", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
