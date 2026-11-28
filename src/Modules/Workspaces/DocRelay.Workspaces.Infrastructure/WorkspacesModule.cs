using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Workspaces.Infrastructure;

/// <summary>Service registration for the Workspaces module. Persistence and handlers arrive with their stories.</summary>
public sealed class WorkspacesModule : IModule
{
    public string Name => "Workspaces";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
