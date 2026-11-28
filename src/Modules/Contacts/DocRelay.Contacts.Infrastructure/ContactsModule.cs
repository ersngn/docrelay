using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Contacts.Infrastructure;

/// <summary>Service registration for the Contacts module. Persistence and handlers arrive with their stories.</summary>
public sealed class ContactsModule : IModule
{
    public string Name => "Contacts";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
