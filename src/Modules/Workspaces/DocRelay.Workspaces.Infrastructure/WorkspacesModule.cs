using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Workspaces.Infrastructure;

/// <summary>Service registration for the Workspaces module. Handlers and entities arrive with their stories.</summary>
public sealed class WorkspacesModule : IModule
{
    public string Name => "Workspaces";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<WorkspacesDbContext>(WorkspacesDbContext.SchemaName);
    }
}
