using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Modules;
using DocRelay.BuildingBlocks.Infrastructure.Validation;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Consent;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Abuse;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Consent;
using DocRelay.Identity.Infrastructure.Mfa;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Sessions;
using DocRelay.Identity.Infrastructure.Validation;
using DocRelay.Identity.Infrastructure.Verification;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure;

/// <summary>
/// Composition of the Identity module (I01-T01): the control-plane context and transaction, the Application handlers
/// and their ports, the ASP.NET Core Identity adapters (user creation and the password policy only), verification
/// cryptography and persistence, and the encrypted outbound producer. Nothing connects or reads keys at startup.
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
        services.AddSingleton(static sp => sp.GetRequiredService<IOptions<EmailVerificationOptions>>().Value.ToIssuanceSettings());

        // Verification: cryptography (singletons, no state), persistence and the database clock (scoped).
        services.AddSingleton<VerificationTokenKeys>();
        services.AddSingleton<OutboundMessageProtector>();
        services.AddSingleton<IVerificationReadiness, IdentityReadiness>();
        services.AddSingleton<IEnumerationDecoy, VerificationTimingDecoy>();
        services.AddSingleton<IVerificationTokenService, VerificationTokenService>();
        services.AddScoped<IVerificationClock, DatabaseVerificationClock>();
        services.AddScoped<IVerificationTokenStore, VerificationTokenStore>();
        services.AddScoped<IVerificationEmailQueue, VerificationEmailQueue>();

        // Consent at activation (ADR-015 Amendment A5): the published versions and the append-only records.
        services.AddOptions<ConsentOptions>().Bind(configuration.GetSection(ConsentOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ConsentOptions>, ConsentOptionsValidator>();
        services.AddSingleton<IConsentPolicy, ConsentPolicy>();
        services.AddSingleton<IConsentDriftLog, ConsentDriftLog>();
        services.AddScoped<IConsentRecorder, ConsentRecorder>();

        // Shared per-client quotas of the anonymous operations (ADR-015 Amendment A6).
        services.AddSingleton<QuotaPartitionKey>();
        services.AddScoped<IRequestQuotaStore, RequestQuotaStore>();
        services.AddScoped<RequestQuota>();

        // Accounts: ASP.NET Core Identity (user creation and password policy) behind the Application ports.
        services.AddScoped<IAccountStore, AccountStore>();
        services.AddScoped<IPasswordCredentials, PasswordCredentials>();
        services.AddIdentityCore<DocRelayUser>(static options =>
            {
                options.User.RequireUniqueEmail = true;
                // The user name is the email address, validated by the request validator; no extra character rule.
                options.User.AllowedUserNameCharacters = "";
                // The committed contract is the password policy: 12–128 characters, no composition rules.
                options.Password.RequiredLength = AccountRules.PasswordMinLength;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredUniqueChars = 1;
                options.SignIn.RequireConfirmedEmail = true;
                options.Lockout.AllowedForNewUsers = true;
            })
            .AddUserStore<IdentityUserStore>();

        // Business sessions (I02, ADR-015 A8): credential read, password verification, durable sessions, validation.
        services.AddOptions<SessionOptions>().Bind(configuration.GetSection(SessionOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SessionOptions>, SessionOptionsValidator>();
        services.AddSingleton<SyntheticPasswordHash>();
        services.AddScoped<ICredentialStore, CredentialStore>();
        services.AddScoped<IPasswordVerifier, PasswordVerifier>();
        services.AddScoped<ISessionStore, SessionStore>();
        services.AddScoped<ISessionValidator, SessionValidator>();

        // I04 (ADR-015 A11): MFA, second-factor budgets, step-up grants, own sessions.
        services.TryAddSingleton(StepUpActions.Default); // the closed action table (I04 design §5.10); tests may add scoped actions
        services.AddScoped<IMfaStore, MfaStore>();
        services.TryAddScoped<IMfaSecretProtector, UnavailableMfaSecretProtector>(); // the API host registers the ring-backed one
        services.AddSingleton<IRecoveryCodeHasher, RecoveryCodeHasher>();
        services.AddScoped<SecondFactorCheck>();
        services.AddMetrics(); // I04-SEC-02: IMeterFactory for the refusal counter (idempotent; the hosts register it too)
        services.AddSingleton<AccountAdmission>(); // I04-SEC-01: per process (the control pool it protects is per process)

        // Application use cases.
        services.AddScoped<VerificationIssuer>();
        services.AddScoped<VerificationReissue>();
        services.AddCommandHandler<RegisterCommand, Acknowledgement, RegisterHandler>();
        services.AddCommandHandler<VerifyEmailCommand, Acknowledgement, VerifyEmailHandler>();
        services.AddCommandHandler<ResendVerificationCommand, Acknowledgement, ResendVerificationHandler>();
        services.AddRequestValidator<RegisterCommand, RegisterCommandValidator>();
        services.AddRequestValidator<VerifyEmailCommand, VerifyEmailCommandValidator>();
        services.AddRequestValidator<ResendVerificationCommand, ResendVerificationCommandValidator>();
        services.AddCommandHandler<SignInCommand, SignInOutcome, SignInHandler>();
        services.AddRequestValidator<SignInCommand, SignInCommandValidator>();
        services.AddCommandHandler<SignOutCommand, bool, SignOutHandler>();
        services.AddRequestAuthorizer<SignOutCommand, SignOutAuthorizer>();
        services.AddCommandHandler<VerifySignInMfaCommand, Limitable<CreatedSession>, VerifySignInMfaHandler>();
        services.AddRequestValidator<VerifySignInMfaCommand, VerifySignInMfaCommandValidator>();
        services.AddCommandHandler<BeginMfaSetupCommand, MfaSetupView, BeginMfaSetupHandler>();
        services.AddRequestAuthorizer<BeginMfaSetupCommand, OwnSessionAuthorizer<BeginMfaSetupCommand>>();
        services.AddCommandHandler<ConfirmMfaCommand, Limitable<ConfirmedMfa>, ConfirmMfaHandler>();
        services.AddRequestAuthorizer<ConfirmMfaCommand, OwnSessionAuthorizer<ConfirmMfaCommand>>();
        services.AddRequestValidator<ConfirmMfaCommand, ConfirmMfaCommandValidator>();
        services.AddCommandHandler<DisableMfaCommand, Limitable<CreatedSession>, DisableMfaHandler>();
        services.AddRequestAuthorizer<DisableMfaCommand, OwnSessionAuthorizer<DisableMfaCommand>>();
        services.AddRequestValidator<DisableMfaCommand, DisableMfaCommandValidator>();
        services.AddCommandHandler<StepUpCommand, Limitable<StepUpGranted>, StepUpHandler>();
        services.AddRequestAuthorizer<StepUpCommand, OwnSessionAuthorizer<StepUpCommand>>();
        services.AddRequestValidator<StepUpCommand, StepUpCommandValidator>();
        services.AddCommandHandler<RevokeSessionCommand, bool, RevokeSessionHandler>();
        services.AddRequestAuthorizer<RevokeSessionCommand, OwnSessionAuthorizer<RevokeSessionCommand>>();
        services.AddQueryHandler<ListSessionsQuery, Page<SessionView>, ListSessionsHandler>();
        services.AddRequestAuthorizer<ListSessionsQuery, OwnSessionAuthorizer<ListSessionsQuery>>();
        services.AddQueryHandler<GetMfaStatusQuery, bool, GetMfaStatusHandler>();
        services.AddRequestAuthorizer<GetMfaStatusQuery, OwnSessionAuthorizer<GetMfaStatusQuery>>();
    }
}
