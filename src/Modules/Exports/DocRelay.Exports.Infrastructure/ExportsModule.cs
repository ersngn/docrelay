using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Exports.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Exports.Infrastructure;

/// <summary>Service registration for the Exports module. Handlers and entities arrive with their stories.</summary>
public sealed class ExportsModule : IModule
{
    public string Name => "Exports";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<ExportsDbContext>(ExportsDbContext.SchemaName);
    }
}
