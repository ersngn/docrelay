using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

namespace DocRelay.Api;

/// <summary>
/// API host composition, shared by <c>Program</c> and the in-process pipeline tests, so tests exercise the
/// exact production pipeline (ADR-014 §3). Only <c>Program</c> decides which endpoint modules are mapped.
/// </summary>
public static class ApiHost
{
    public static void ConfigureServices(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        foreach (var module in ApiModuleCatalog.Modules)
        {
            module.AddServices(builder.Services, builder.Configuration);
        }

        builder.Services.AddDocRelayCqrs();
        // Outbox and messaging context. Idempotent writes stay fail-closed (503) until the durable store is
        // switched on after its PostgreSQL verification (ADR-014 F04 amendment A3).
        builder.Services.AddDocRelayMessaging(builder.Configuration, durableIdempotency: false);
        builder.Services.AddDocRelayApi(builder.Configuration);
        builder.Services.AddHealthChecks();
    }

    public static WebApplication Build(WebApplicationBuilder builder, IEnumerable<IEndpointModule> endpointModules)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var app = builder.Build();
        app.UseDocRelayApi();
        app.MapDocRelayApi(endpointModules);

        // Liveness has no dependency checks (SAD §14); infrastructure, outside the /api/v1 contract (ADR-012).
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = static _ => false }).AllowAnonymous();
        return app;
    }
}
