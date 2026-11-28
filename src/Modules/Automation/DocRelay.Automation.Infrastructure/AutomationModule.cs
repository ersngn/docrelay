using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Automation.Infrastructure;

/// <summary>Service registration for the Automation module. Persistence and handlers arrive with their stories.</summary>
public sealed class AutomationModule : IModule
{
    public string Name => "Automation";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
