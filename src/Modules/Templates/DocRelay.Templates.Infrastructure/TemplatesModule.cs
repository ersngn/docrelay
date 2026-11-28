using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Templates.Infrastructure;

/// <summary>Service registration for the Templates module. Persistence and handlers arrive with their stories.</summary>
public sealed class TemplatesModule : IModule
{
    public string Name => "Templates";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
