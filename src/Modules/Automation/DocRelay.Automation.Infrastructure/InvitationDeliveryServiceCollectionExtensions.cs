using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.Automation.Infrastructure.Delivery;
using DocRelay.Automation.Infrastructure.Persistence;
using DocRelay.Automation.Infrastructure.Protection;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Automation.Infrastructure;

public static class InvitationDeliveryServiceCollectionExtensions
{
    /// <summary>
    /// The Worker's delivery of invitation emails (N01 design §4.4–§4.6): the send job with its one provider call, the expiry job, the read-only side of the key
    /// ring, and the gate of the email lane. A missing or invalid setting closes that lane and stops nothing else. The API never calls this.
    /// </summary>
    /// <param name="services">The Worker's services, after the module's.</param>
    /// <param name="configuration">Holds <c>Automation:EmailDelivery</c>, <c>Automation:NotificationProtection</c> and <c>Email:Smtp</c>.</param>
    /// <param name="environmentName">The host's environment.</param>
    /// <param name="otherKeyDirectories">Every key directory this host has configured for another ring; the notification ring refuses to share one.</param>
    public static IServiceCollection AddInvitationDelivery(this IServiceCollection services, IConfiguration configuration, string environmentName,
        params string?[] otherKeyDirectories)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddEmailSender(configuration.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>() ?? new SmtpOptions(), environmentName); // one sender per host
        services.AddOptions<InvitationDeliveryOptions>().Bind(configuration.GetSection(InvitationDeliveryOptions.SectionName));
        services.AddOptions<NotificationProtectionOptions>().Bind(configuration.GetSection(NotificationProtectionOptions.SectionName));
        services.AddSingleton(new DeliveryEnvironment(environmentName));
        services.AddSingleton(OtherKeyDirectories.Of(otherKeyDirectories));
        services.AddSingleton<InvitationPayloadReader>();
        services.AddSingleton<IInvitationPayloadReader>(static sp => sp.GetRequiredService<InvitationPayloadReader>());
        services.AddSingleton<RecipientLinks>();
        services.AddSingleton<IInvitationEmailComposer, InvitationEmailComposer>();
        services.AddScoped<INotificationDeliveryStore, NotificationDeliveryStore>();
        services.AddScoped<InvitationPreparation>();
        services.AddScoped<DeliveryRecorder>();
        services.AddExternalJob<InvitationSendJob, InvitationEmailExecutor>(NotificationJobs.SendInvitation);
        services.AddDatabaseJob<NotificationExpiryJob>(NotificationJobs.ExpireNotification);
        services.AddJobLaneGate<InvitationEmailGate>(JobLane.Email);
        return services;
    }
}
