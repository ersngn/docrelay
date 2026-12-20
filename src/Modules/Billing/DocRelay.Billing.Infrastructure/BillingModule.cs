using DocRelay.Billing.Application.Subscriptions;
using DocRelay.Billing.Application.Trials;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.Billing.Infrastructure.Quotas;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Billing.Infrastructure;

/// <summary>
/// Composition of the Billing module (B01-T01): the tenant context, the production entitlement provider
/// (<see cref="SubscriptionEntitlementQuery"/>, replacing ENT-00's default), the <c>billing.trial-provisioning</c> consumer of
/// <see cref="WorkspaceCreated"/>, getSubscription and listEligiblePrices (<c>billing.read</c>), and (B01-T02) the quota
/// reservation port and getUsage (<c>billing.usage</c>).
/// Nothing connects at startup.
/// </summary>
public sealed class BillingModule : IModule
{
    public string Name => "Billing";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<BillingDbContext>(BillingDbContext.SchemaName);

        // ENT-00 (ADR-015 §7): the Billing module is the only registrant of the entitlement port. An earlier registration is
        // refused; a later one is caught by the composition and architecture tests (T-07, ARCH-E2).
        if (services.Any(static d => d.ServiceType == typeof(IEntitlementQuery)))
        {
            throw new InvalidOperationException("IEntitlementQuery is registered by the Billing module only.");
        }

        services.AddScoped<IEntitlementQuery, SubscriptionEntitlementQuery>();

        services.AddScoped<BillingStore>();
        services.AddScoped<ITrialProvisioningStore>(static sp => sp.GetRequiredService<BillingStore>());
        services.AddScoped<IBillingReadStore>(static sp => sp.GetRequiredService<BillingStore>());

        // B01 design §5.3: the first production consumer. The F04 runtime stores its inbox row and effect in one tenant transaction.
        services.AddIntegrationEventHandler<WorkspaceCreated, TrialProvisioningHandler>(WorkspaceCreated.Name, TrialProvisioningHandler.Consumer);

        services.AddScoped<BillingReadAuthorizer>();
        services.AddQueryHandler<GetSubscriptionQuery, SubscriptionDetails, GetSubscriptionHandler>();
        services.AddRequestAuthorizer<GetSubscriptionQuery, BillingReadAuthorizer>();
        services.AddQueryHandler<ListEligiblePricesQuery, Page<PriceDetails>, ListEligiblePricesHandler>();
        services.AddRequestAuthorizer<ListEligiblePricesQuery, BillingReadAuthorizer>();

        // B01-T02 (design §5.6, §5.8): the quota reservation port (no production caller yet; each consumer story adds its own)
        // and getUsage.
        services.AddScoped<IUsageReservations, UsageReservations>();
        services.AddQueryHandler<GetUsageQuery, UsageDetails, GetUsageHandler>();
        services.AddRequestAuthorizer<GetUsageQuery, BillingReadAuthorizer>();
    }
}
