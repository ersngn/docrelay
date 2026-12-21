using DocRelay.Audit.Application;
using DocRelay.Audit.Contracts;
using DocRelay.Audit.Domain;
using DocRelay.Audit.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.Audit.Infrastructure;

/// <summary>
/// Service registration for the Audit module (U01). It owns the <see cref="AuditRequested"/> event contract (registered here once
/// for every producer), its <c>audit.recorder</c> consumer, the append-only store, the <see cref="IActivityQuery"/> read port and
/// the consumer catch-up subscription (ADR-016 Amendment A1) for the historical backfill (ADR-015 A9.6).
/// </summary>
public sealed class AuditModule : IModule
{
    public string Name => "Audit";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<AuditDbContext>(AuditDbContext.SchemaName);
        services.AddIntegrationEvent<AuditRequested>(AuditRequested.Name, AuditRequested.SchemaVersion);

        services.TryAddSingleton(AuditCatalog.Default);
        services.AddScoped<IAuditEventStore, AuditEventStore>();
        services.AddScoped<IActivityQuery, ActivityQuery>();
        services.AddIntegrationEventHandler<AuditRequested, AuditRecorder>(AuditRequested.Name, AuditRecorder.Consumer);

        // The backfill effect check of this consumer (ADR-015 A9.6, U01 design §5.4.8); the Worker host subscribes the pair.
        services.AddScoped<IConsumerEffectVerifier, AuditEffectVerifier>();
    }
}
