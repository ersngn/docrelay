using DocRelay.Automation.Infrastructure;
using DocRelay.BuildingBlocks.Endpoints;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Endpoints.Sessions;
using DocRelay.Identity.Infrastructure.Outbound;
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

        // Pool sizes of this host, and a shutdown timeout above the worst-case wait of a commit in flight (P1-D.2).
        builder.Services.AddSingleton(HostDatabaseLimits.Api);
        builder.Services.Configure<HostOptions>(static o => o.ShutdownTimeout = HostDatabaseLimits.ShutdownTimeout);
        builder.Services.AddDocRelayCqrs();
        // Outbox, messaging context and the durable PostgreSQL idempotency store (ADR-014 F04 amendment A3: switched on
        // after U1-U19 and the transactional store contract suite passed on PostgreSQL). Idempotent writes still fail
        // closed (503) when no tenant unit of work is active.
        builder.Services.AddDocRelayMessaging(builder.Configuration, durableIdempotency: true);
        builder.Services.AddDocRelayApi(builder.Configuration);
        // T02: the process-local admission gate and lookup coalescer (OD-T02-16); no pool ships before calibration.
        builder.Services.AddDocRelayAdmission(builder.Configuration);
        // The business session scheme (I02, ADR-015 A8.1): the API's default authentication scheme.
        builder.Services.AddBusinessSessionAuthentication();
        // The producer of invitation emails (N01): only this host may encrypt, with a key ring that is neither of its other two.
        builder.Services.AddInvitationNotifications(builder.Configuration,
            builder.Configuration[$"{ApiDataProtectionOptions.SectionName}:{nameof(ApiDataProtectionOptions.KeyDirectory)}"],
            builder.Configuration[$"{OutboundProtectionOptions.SectionName}:{nameof(OutboundProtectionOptions.KeyDirectory)}"]);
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
