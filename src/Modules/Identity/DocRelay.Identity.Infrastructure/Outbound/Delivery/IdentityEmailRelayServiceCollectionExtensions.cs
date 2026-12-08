using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

public static class IdentityEmailRelayServiceCollectionExtensions
{
    /// <summary>
    /// The Worker's Identity email relay (ADR-015 §8, Amendment A7): the email sender (<c>Email:Smtp</c>, disabled when
    /// absent or invalid), the <c>docrelay_mailer</c> data source (only when <c>ConnectionStrings:DocRelayMailer</c> is
    /// set), the relay's read-only view of the API's key ring (<c>Identity:OutboundProtection:KeyDirectory</c>, never
    /// generating keys) and the relay itself (<c>Identity:EmailDelivery</c>). A missing or invalid piece leaves the relay
    /// not ready instead of stopping the host. The API host never calls this.
    /// </summary>
    public static IServiceCollection AddIdentityEmailRelay(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddEmailSender(configuration.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>() ?? new SmtpOptions(), environmentName);

        var options = configuration.GetSection(IdentityEmailRelayOptions.SectionName).Get<IdentityEmailRelayOptions>() ?? new IdentityEmailRelayOptions();
        var problems = options.Problems(environmentName);
        var mailerConnection = configuration.GetConnectionString(MailerDataSource.ConnectionStringName);
        var keyRing = configuration.GetSection(OutboundProtectionOptions.SectionName).Get<OutboundProtectionOptions>() ?? new OutboundProtectionOptions();

        if (!string.IsNullOrWhiteSpace(mailerConnection))
        {
            services.AddSingleton(_ => MailerDataSource.Create(mailerConnection));
            services.AddSingleton<IOutboundMessageQueue, OutboundMessageQueue>();
        }

        // The Worker never creates keys (D3): its only OutboundMessageProtector is the relay-mode one. This replaces the
        // module's producer-mode registration, so nothing else resolved in the Worker can generate a key either.
        var recheck = problems.Contains(nameof(IdentityEmailRelayOptions.KeyRingCheckInterval)) ? TimeSpan.FromMinutes(1) : options.KeyRingCheckInterval;
        services.Replace(ServiceDescriptor.Singleton(_ => OutboundMessageProtector.ForRelay(keyRing, recheck)));
        services.AddSingleton(sp => new OutboundPayloadReader(sp.GetRequiredService<OutboundMessageProtector>()));
        services.AddSingleton(sp =>
        {
            var origin = IdentityEmailRelayOptions.ParsePortalOrigin(options.PortalOrigin, environmentName);
            return new IdentityEmailRelay(
                sp.GetRequiredService<IEmailSender>(),
                sp.GetService<IOutboundMessageQueue>(),
                sp.GetRequiredService<OutboundPayloadReader>(),
                origin is null ? null : new VerificationEmailComposer(origin),
                options,
                problems,
                sp.GetRequiredService<ILogger<IdentityEmailRelay>>());
        });
        services.AddSingleton(options);
        return services;
    }
}
