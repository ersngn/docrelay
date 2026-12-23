using DocRelay.Automation.Application.Invitations.Queueing;
using DocRelay.Automation.Contracts;
using DocRelay.Automation.Infrastructure.Persistence;
using DocRelay.Automation.Infrastructure.Protection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.Automation.Infrastructure;

public static class InvitationNotificationsServiceCollectionExtensions
{
    /// <summary>
    /// The API host's producer of invitation emails (N01 design §4.2): it replaces the module's unavailable port. Everything is registered by type, without a
    /// factory (ADR-019 §2.5.2). Nothing is read at start-up; without a usable key ring the port answers <see cref="InvitationQueueStatus.Unavailable"/>.
    /// The Worker never calls this.
    /// </summary>
    /// <param name="services">The API's services, after the module's.</param>
    /// <param name="configuration">Holds <c>Automation:NotificationProtection</c>.</param>
    /// <param name="otherKeyDirectories">Every key directory this host has configured for another ring; the notification ring refuses to share one.</param>
    public static IServiceCollection AddInvitationNotifications(this IServiceCollection services, IConfiguration configuration, params string?[] otherKeyDirectories)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<NotificationProtectionOptions>().Bind(configuration.GetSection(NotificationProtectionOptions.SectionName));
        services.AddSingleton(OtherKeyDirectories.Of(otherKeyDirectories));
        services.AddSingleton<IInvitationPayloadProtector, InvitationPayloadProtector>();
        services.AddScoped<INotificationQueueStore, NotificationQueueStore>();
        services.Replace(ServiceDescriptor.Scoped<IInvitationNotifications, InvitationNotifications>());
        return services;
    }
}
