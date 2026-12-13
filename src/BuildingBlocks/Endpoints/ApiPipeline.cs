using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Pagination;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using System.Net;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DocRelay.BuildingBlocks.Endpoints;

/// <summary>
/// The common HTTP request/response pipeline of the API host (ADR-014 §3). Hosts call
/// <see cref="AddDocRelayApi"/>, <see cref="UseDocRelayApi"/> and <see cref="MapDocRelayApi"/> in that order.
/// </summary>
public static class ApiPipeline
{
    public const string BasePath = "/api/v1";

    /// <summary>Configuration of trusted reverse proxies (<c>KnownProxies</c>: exact IP addresses).</summary>
    public const string ForwardedHeadersSection = "Api:ForwardedHeaders";

#pragma warning disable CA1506 // the API's composition root: registering every part of the pipeline is its job
    public static IServiceCollection AddDocRelayApi(this IServiceCollection services, IConfiguration configuration)
#pragma warning restore CA1506
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.ConfigureHttpJsonOptions(static o => ApiJson.Configure(o.SerializerOptions));
        // Binding failures are a plain 400 in every environment: Development would otherwise throw, and the exception
        // handler would log the JSON reader's message, which can name a request member (I01-T03 redaction, A10).
        services.Configure<RouteHandlerOptions>(static o => o.ThrowOnBadRequest = false);
        services.AddHttpContextAccessor();
        services.Replace(ServiceDescriptor.Scoped<ICurrentActor, HttpCurrentActor>());

        // No authentication scheme here: the hosts add the business scheme (I02); other audiences add theirs (ADR-014 §3).
        services.AddAuthentication();
        services.AddAuthorization();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ProblemAuthorizationResultHandler>();

        services.AddOptions<CsrfOptions>().Configure(options =>
        {
            foreach (var origin in configuration.GetSection(CsrfOptions.SectionName + ":AllowedOrigins").Get<string[]>() ?? [])
            {
                options.AllowedOrigins.Add(origin);
            }
        });
        services.AddAntiforgery(static options =>
        {
            options.HeaderName = CsrfOptions.HeaderName;
            // Form-body token extraction is intentionally disabled (SEC-CSRF-01): the supported contract requires the
            // X-CSRF-Token header, and without the header a form request must not have its body read or parsed before the
            // 403. The framework requires a field name, so this one stays; it is never read.
            options.SuppressReadingTokenFromFormBody = true;
            options.FormFieldName = "__dr_csrf";
            options.Cookie.Name = CsrfOptions.CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
            options.SuppressXFrameOptionsHeader = false;
        });
        // The host refuses to start if the effective options re-enable form-body token reading (SEC-CSRF-01, A1v).
        services.AddOptions<AntiforgeryOptions>().ValidateOnStart();
        services.AddSingleton<IValidateOptions<AntiforgeryOptions>, AntiforgeryHeaderOnlyOptionsValidator>();

        // The persistent API key ring (session cookie, antiforgery, cursors) and session-bound antiforgery (I02, A8.5).
        services.AddDocRelayApiDataProtection(configuration);
        services.TryAddSingleton<ICursorProtector, DataProtectionCursorProtector>();

        // Rate limits are attached per endpoint (ApiRateLimiting); rejections are Problem Details with Retry-After.
        services.TryAddSingleton<UnattributedRequestLog>();
        services.AddRateLimiter(static options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = ApiRateLimiting.RejectAsync;
        });

        // Forwarded headers only from proxies the deployment lists explicitly (Api:ForwardedHeaders:KnownProxies). The
        // framework trusts EVERY source when both trusted lists are empty, so without a configured proxy forwarded-header
        // processing is switched off entirely (a spoofed X-Forwarded-For/-Proto must never move the client address used
        // for rate limiting or satisfy the CSRF HTTPS check).
        var knownProxies = configuration.GetSection(ForwardedHeadersSection + ":KnownProxies").Get<string[]>() ?? [];
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = knownProxies.Length == 0
                ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
#pragma warning disable ASPDEPR005 // the obsolete list is cleared too, so no loopback default can survive in either list
            options.KnownNetworks.Clear();
#pragma warning restore ASPDEPR005
            options.KnownProxies.Clear();
            foreach (var proxy in knownProxies)
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy));
            }
        });
        return services;
    }

    public static WebApplication UseDocRelayApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Client address and scheme from explicitly trusted proxies only (see AddDocRelayApi).
        app.UseForwardedHeaders();

        // Unhandled exceptions: 500 INTERNAL_ERROR without any exception detail (malformed requests: 400).
        app.UseExceptionHandler(static handler => handler.Run(static context =>
        {
            var failure = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            var error = failure is BadHttpRequestException bad
                ? new Error(ProblemCatalog.ForFrameworkStatus(bad.StatusCode).Code)
                : new Error(ErrorCodes.InternalError);
            return ApiProblem.WriteAsync(context, error);
        }));

        // Bare framework statuses (404, 405, 415, malformed JSON 400, …) become Problem Details too.
        app.UseStatusCodePages(static context =>
        {
            var (status, code) = ProblemCatalog.ForFrameworkStatus(context.HttpContext.Response.StatusCode);
            return ApiProblem.WriteAsync(context.HttpContext, new Error(code), status);
        });

        // Private API responses must never be cached, including errors (API guide §1).
        app.Use(static (context, next) =>
        {
            context.Response.OnStarting(static state =>
            {
                ((HttpContext)state).Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            }, context);
            return next(context);
        });

        app.UseRouting();
        // Endpoint rate limits run before CSRF and authentication, so floods are cut off early.
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseMiddleware<CsrfProtectionMiddleware>();
        app.UseAuthorization();
        // G1 (SEC-BOOTSTRAP-01): an endpoint with a RequestBodyLimit runs only when the server enforces that limit. It runs
        // after the rate limiter, CSRF and authorization refusals (429, 403/401; routing's 415 endpoint carries no limit),
        // and before the endpoint reads the body.
        app.UseMiddleware<RequestBodyLimitGuard>();
        return app;
    }

    /// <summary>
    /// Maps <c>/api/v1</c> with one route group per module (tagged by module name). Every endpoint requires an
    /// authenticated caller unless it explicitly calls <c>AllowAnonymous()</c> (fail closed).
    /// </summary>
    public static RouteGroupBuilder MapDocRelayApi(this IEndpointRouteBuilder app, IEnumerable<IEndpointModule> modules)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(modules);

        var api = app.MapGroup(BasePath).RequireAuthorization();
        foreach (var module in modules)
        {
            module.MapEndpoints(api.MapGroup("").WithTags(module.Name));
        }

        return api;
    }
}
