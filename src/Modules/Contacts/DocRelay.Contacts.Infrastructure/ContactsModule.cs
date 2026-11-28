using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Contacts.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Contacts.Infrastructure;

/// <summary>Service registration for the Contacts module. Handlers and entities arrive with their stories.</summary>
public sealed class ContactsModule : IModule
{
    public string Name => "Contacts";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<ContactsDbContext>(ContactsDbContext.SchemaName);
    }
}
