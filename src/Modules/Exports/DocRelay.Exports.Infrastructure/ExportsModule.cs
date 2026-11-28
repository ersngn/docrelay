using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Exports.Infrastructure;

/// <summary>Service registration for the Exports module. Persistence and handlers arrive with their stories.</summary>
public sealed class ExportsModule : IModule
{
    public string Name => "Exports";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
