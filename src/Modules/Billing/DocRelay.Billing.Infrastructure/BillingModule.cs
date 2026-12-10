using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Billing.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Billing.Infrastructure;

/// <summary>Service registration for the Billing module. Handlers and entities arrive with their stories.</summary>
public sealed class BillingModule : IModule
{
    public string Name => "Billing";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<BillingDbContext>(BillingDbContext.SchemaName);

        // ENT-00 (ADR-015 §7): the fail-closed entitlement default until B01 replaces it here. The Billing module is the only
        // registrant: an earlier registration is refused; a later one is caught by the composition and architecture tests.
        if (services.Any(static d => d.ServiceType == typeof(IEntitlementQuery)))
        {
            throw new InvalidOperationException("IEntitlementQuery is registered by the Billing module only.");
        }

        services.AddScoped<IEntitlementQuery, NoEntitlementQuery>();
    }
}
