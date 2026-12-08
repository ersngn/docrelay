using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DocRelay.BuildingBlocks.Infrastructure.Email;

public static class EmailServiceCollectionExtensions
{
    /// <summary>Why the sender is disabled when <c>Email:Smtp:Host</c> is absent.</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>
    /// Registers the email transport (ADR-015 §8, Amendment A7) for options the host bound from <c>Email:Smtp</c>: the SMTP
    /// sender when they are valid,
    /// otherwise <see cref="DisabledEmailSender"/> — absent configuration (<see cref="NotConfigured"/>) or invalid
    /// configuration (the invalid setting names, never values). Invalid configuration disables email instead of stopping
    /// the host, so the host's other work keeps running (failure isolation); the caller reports the reason.
    /// </summary>
    public static IServiceCollection AddEmailSender(this IServiceCollection services, SmtpOptions options, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        var problems = options.Problems(environmentName);
        services.TryAddSingleton<IEmailSender>(sp => problems.Count == 0
            ? new SmtpEmailSender(options, sp.GetRequiredService<ILogger<SmtpEmailSender>>())
            : new DisabledEmailSender(problems is [nameof(SmtpOptions.Host)] ? NotConfigured : "invalid_configuration: " + string.Join(", ", problems)));
        return services;
    }
}
