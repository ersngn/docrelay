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

        using var response = await client.GetAsync(new Uri("/api/v1/contacts", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"code\":\"NOT_FOUND\"", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    /// <summary>
    /// I01-T01 maps the first business routes: exactly the four public Identity operations; I02 adds the session routes
    /// and W01 the three Workspaces operations. Still no authentication
    /// scheme (sign-in is I02); every route is anonymous, rate limited and CSRF-protected (no exemption).
    /// </summary>
    [Fact]
    public async Task Production_host_has_only_the_business_session_scheme_and_maps_only_the_identity_workspaces_contacts_templates_and_billing_routes()
    {
        var schemes = (await factory.Services.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>().GetAllSchemesAsync()).ToList();
        var defaultScheme = await factory.Services.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync();
        var endpoints = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1", StringComparison.Ordinal) == true)
            .ToList();
        string Route(Microsoft.AspNetCore.Routing.RouteEndpoint e) =>
            $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}";

        // I02 (ADR-015 A8.1): exactly one scheme, the business session handler, and it is the default.
        Assert.Equal([global::DocRelay.Identity.Endpoints.Sessions.BusinessSessionAuthenticationHandler.SchemeName], schemes.Select(s => s.Name));
        Assert.Equal(global::DocRelay.Identity.Endpoints.Sessions.BusinessSessionAuthenticationHandler.SchemeName, defaultScheme?.Name);
        Assert.Equal(
            // W01 adds the three Workspaces operations, C01 the six Contacts operations, T02 the nine Templates operations, T03
            // three more, W02 the three workspace settings operations and B01 the three billing reads
            // (authenticated: none is in the anonymous list below); I04 the second sign-in step (anonymous) and seven /me
            // operations; U01 the Workspaces-owned activity list (CR-U01-01). Ordinal order.
            ["DELETE /api/v1/auth/session",
             "DELETE /api/v1/me/sessions/{sessionId:guid}",
             "GET /api/v1/auth/csrf",
             "GET /api/v1/auth/session",
             "GET /api/v1/me/mfa",
             "GET /api/v1/me/sessions",
             "GET /api/v1/workspaces/",
             "GET /api/v1/workspaces/{workspaceId:guid}",
             "GET /api/v1/workspaces/{workspaceId:guid}/activity",
             "GET /api/v1/workspaces/{workspaceId:guid}/billing/prices",
             "GET /api/v1/workspaces/{workspaceId:guid}/billing/subscription",
             "GET /api/v1/workspaces/{workspaceId:guid}/billing/usage",
             "GET /api/v1/workspaces/{workspaceId:guid}/contacts/",
             "GET /api/v1/workspaces/{workspaceId:guid}/contacts/{contactId:guid}",
             "GET /api/v1/workspaces/{workspaceId:guid}/settings",
             "GET /api/v1/workspaces/{workspaceId:guid}/templates/",
             "GET /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}",
             "GET /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/draft",
             "GET /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/versions",
             "GET /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/versions/{templateVersionId:guid}",
             "PATCH /api/v1/workspaces/{workspaceId:guid}",
             "PATCH /api/v1/workspaces/{workspaceId:guid}/contacts/{contactId:guid}",
             "PATCH /api/v1/workspaces/{workspaceId:guid}/settings",
             "PATCH /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}",
             "POST /api/v1/auth/email/resend",
             "POST /api/v1/auth/email/verify",
             "POST /api/v1/auth/mfa/verify",
             "POST /api/v1/auth/register",
             "POST /api/v1/auth/session",
             "POST /api/v1/me/mfa/confirm",
             "POST /api/v1/me/mfa/disable",
             "POST /api/v1/me/mfa/setup",
             "POST /api/v1/me/step-up",
             "POST /api/v1/workspaces/",
             "POST /api/v1/workspaces/{workspaceId:guid}/contacts/",
             "POST /api/v1/workspaces/{workspaceId:guid}/contacts/{contactId:guid}/archive",
             "POST /api/v1/workspaces/{workspaceId:guid}/contacts/{contactId:guid}/restore",
             "POST /api/v1/workspaces/{workspaceId:guid}/templates/",
             "POST /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/archive",
             "POST /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/draft",
             "POST /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/draft/publish",
             "POST /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/duplicate",
             "PUT /api/v1/workspaces/{workspaceId:guid}/templates/{templateId:guid}/draft"],
            endpoints.Select(Route).Order(StringComparer.Ordinal));
        Assert.All(endpoints, e =>
        {
            // Every route but sign-out (an authenticated revocation of the caller's own session) is rate limited per client.
            Assert.Equal(Route(e) != "DELETE /api/v1/auth/session",
                e.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>() is not null);
            Assert.Null(e.Metadata.GetMetadata<DocRelay.BuildingBlocks.Endpoints.Security.CsrfExemptMetadata>());
        });

        // The anonymous routes are exactly the pre-sign-in ones; the session state and sign-out require authorization
        // (an anonymous group would override endpoint authorization: design note I02 §12.2 R2).
        Assert.Equal(
            ["GET /api/v1/auth/csrf", "POST /api/v1/auth/email/resend", "POST /api/v1/auth/email/verify", "POST /api/v1/auth/mfa/verify",
             "POST /api/v1/auth/register", "POST /api/v1/auth/session"],
            endpoints.Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null).Select(Route).Order(StringComparer.Ordinal));
    }
}
