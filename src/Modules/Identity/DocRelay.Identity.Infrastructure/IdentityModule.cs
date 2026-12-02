using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Configuration;
using DocRelay.Identity.Infrastructure.Handlers;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Tokens;
using DocRelay.Identity.Infrastructure.Validation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure;

/// <summary>
/// Service registration for the Identity module (I01-T01): the control-plane data source and context, ASP.NET Core
/// Identity on the narrowly scoped store, the persistent verification-token provider, the encrypted outbound producer
/// and the Register, VerifyEmail and ResendVerification commands. Nothing connects or reads keys at startup.
/// </summary>
public sealed class IdentityModule : IModule
{
    public string Name => "Identity";

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDocRelayControlPlane(configuration);
        services.AddControlPlaneDbContext<IdentityModuleDbContext>(IdentityModuleDbContext.SchemaName);

        services.AddOptions<EmailVerificationOptions>().Bind(configuration.GetSection(EmailVerificationOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmailVerificationOptions>, EmailVerificationOptionsValidator>();
        services.AddOptions<VerificationTokenKeyOptions>().Bind(configuration.GetSection(VerificationTokenKeyOptions.SectionName));
        services.AddOptions<OutboundProtectionOptions>().Bind(configuration.GetSection(OutboundProtectionOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<VerificationTokenKeys>();
        services.AddSingleton<OutboundMessageProtector>();
        services.AddSingleton<IdentityReadiness>();
        services.AddSingleton<VerificationTimingDecoy>();
        services.AddScoped<IVerificationClock, DatabaseVerificationClock>();
        services.AddScoped<EmailVerificationTokens>();
        services.AddScoped<VerificationReissue>();
        services.AddScoped<OutboundMessageWriter>();
        services.AddScoped<IdentityUserStore>();

        services.AddIdentityCore<DocRelayUser>(static options =>
            {
                options.User.RequireUniqueEmail = true;
                // The user name is the email address, validated by the request validator; no extra character rule.
                options.User.AllowedUserNameCharacters = "";
                // The committed contract is the password policy: 12–128 characters, no composition rules.
                options.Password.RequiredLength = 12;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredUniqueChars = 1;
                options.SignIn.RequireConfirmedEmail = true;
                options.Lockout.AllowedForNewUsers = true;
                options.Tokens.EmailConfirmationTokenProvider = EmailVerificationTokenProvider.ProviderName;
            })
            .AddUserStore<IdentityUserStore>()
            .AddTokenProvider<EmailVerificationTokenProvider>(EmailVerificationTokenProvider.ProviderName);

        services.AddCommandHandler<RegisterCommand, Acknowledgement, RegisterHandler>();
        services.AddCommandHandler<VerifyEmailCommand, Acknowledgement, VerifyEmailHandler>();
        services.AddCommandHandler<ResendVerificationCommand, Acknowledgement, ResendVerificationHandler>();
        services.AddRequestValidator<RegisterCommand, RegisterCommandValidator>();
        services.AddRequestValidator<VerifyEmailCommand, VerifyEmailCommandValidator>();
        services.AddRequestValidator<ResendVerificationCommand, ResendVerificationCommandValidator>();
    }
}
