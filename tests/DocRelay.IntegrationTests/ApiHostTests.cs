using System.Net;
using DocRelay.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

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
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"code\":\"NOT_FOUND\"", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    /// <summary>
    /// I01-T01 maps the first business routes: exactly the four public Identity operations. Still no authentication
    /// scheme (sign-in is I02); every route is anonymous, rate limited and CSRF-protected (no exemption).
    /// </summary>
    [Fact]
    public async Task Production_host_has_no_authentication_scheme_and_maps_only_the_public_identity_routes()
    {
        var schemes = await factory.Services.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        var endpoints = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1", StringComparison.Ordinal) == true)
            .ToList();

        Assert.Empty(schemes);
        Assert.Equal(
            ["GET /api/v1/auth/csrf", "POST /api/v1/auth/email/resend", "POST /api/v1/auth/email/verify", "POST /api/v1/auth/register"],
            endpoints.Select(e => $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}")
                .Order(StringComparer.Ordinal));
        Assert.All(endpoints, e =>
        {
            Assert.NotNull(e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>());
            Assert.NotNull(e.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>());
            Assert.Null(e.Metadata.GetMetadata<DocRelay.BuildingBlocks.Endpoints.Security.CsrfExemptMetadata>());
        });
    }
}
