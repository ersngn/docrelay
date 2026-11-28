using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Collections.Infrastructure;

/// <summary>Service registration for the Collections module. Persistence and handlers arrive with their stories.</summary>
public sealed class CollectionsModule : IModule
{
    public string Name => "Collections";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
