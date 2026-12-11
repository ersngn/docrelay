using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.Persistence;
using DocRelay.Templates.Infrastructure.RequirementFields;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Templates.Infrastructure;

/// <summary>Service registration for the Templates module. Handlers and entities arrive with their stories.</summary>
public sealed class TemplatesModule : IModule
{
    public string Name => "Templates";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<TemplatesDbContext>(TemplatesDbContext.SchemaName);
        services.AddSingleton<IRequirementFieldCodec, RequirementFieldCodec>();
    }
}
