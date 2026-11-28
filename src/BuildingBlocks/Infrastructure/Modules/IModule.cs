using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.BuildingBlocks.Infrastructure.Modules;

/// <summary>
/// Composition contract each module's Infrastructure implements (SAD §03 "IModule composition").
/// Hosts register modules explicitly; there is no assembly scanning.
/// </summary>
public interface IModule
{
    string Name { get; }

    void AddServices(IServiceCollection services, IConfiguration configuration);
}
