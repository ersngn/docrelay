using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Audit.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Audit.Infrastructure;

/// <summary>
/// Service registration for the Audit module. It owns the <see cref="AuditRequested"/> event contract (registered here once for
/// every producer); its consumer, handlers and entities arrive with U01.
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
    }
}
