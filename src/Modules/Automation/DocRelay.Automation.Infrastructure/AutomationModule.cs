using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Queueing;
using DocRelay.Automation.Contracts;
using DocRelay.Automation.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.Automation.Infrastructure;

/// <summary>
/// Composition of the Automation module (N01): the tenant context, the job declarations (every host that schedules or runs them needs both) and the
/// unavailable form of <see cref="IInvitationNotifications"/>. Each host adds its own side: the API the producer
/// (<see cref="InvitationNotificationsServiceCollectionExtensions.AddInvitationNotifications"/>), the Worker the delivery
/// (<see cref="InvitationDeliveryServiceCollectionExtensions.AddInvitationDelivery"/>). Nothing connects or reads keys at start-up.
/// </summary>
public sealed class AutomationModule : IModule
{
    public string Name => "Automation";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayPersistence(configuration);
        services.AddTenantDbContext<AutomationDbContext>(AutomationDbContext.SchemaName);
        services.AddModuleJobType(NotificationJobs.SendInvitation);
        services.AddModuleJobType(NotificationJobs.ExpireNotification);
        services.TryAddScoped<IInvitationNotifications, UnavailableInvitationNotifications>();
    }
}
