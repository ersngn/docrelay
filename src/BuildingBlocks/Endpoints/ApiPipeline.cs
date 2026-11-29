using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Pagination;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.BuildingBlocks.Endpoints;

/// <summary>
/// The common HTTP request/response pipeline of the API host (ADR-014 §3). Hosts call
/// <see cref="AddDocRelayApi"/>, <see cref="UseDocRelayApi"/> and <see cref="MapDocRelayApi"/> in that order.
/// </summary>
public static class ApiPipeline
{
    public const string BasePath = "/api/v1";

    public static IServiceCollection AddDocRelayApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.ConfigureHttpJsonOptions(static o => ApiJson.Configure(o.SerializerOptions));
        services.AddHttpContextAccessor();
        services.Replace(ServiceDescriptor.Scoped<ICurrentActor, HttpCurrentActor>());

        // No authentication scheme here: authentication stories add theirs (ADR-014 §3).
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
            options.FormFieldName = "__dr_csrf";
            options.Cookie.Name = CsrfOptions.CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
            options.SuppressXFrameOptionsHeader = false;
        });

        services.TryAddSingleton<ICursorProtector, DataProtectionCursorProtector>();
        return services;
    }

    public static WebApplication UseDocRelayApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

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
        app.UseAuthentication();
        app.UseMiddleware<CsrfProtectionMiddleware>();
        app.UseAuthorization();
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
