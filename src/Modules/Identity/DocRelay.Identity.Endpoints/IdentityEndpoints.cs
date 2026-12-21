using System.Resources;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Endpoints.Sessions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.Identity.Endpoints;

/// <summary>Request bodies of the committed contract; unknown members are rejected by the API JSON options.</summary>
/// <summary>Email-first registration (ADR-015 Amendment A2): the email and the client's resolved application locale.</summary>
public sealed record RegisterRequest(string? Email, string? Locale)
{
    public override string ToString() => $"{nameof(RegisterRequest)} {{ redacted }}";
}

/// <summary>
/// Activation (ADR-015 Amendments A2 and A5): the verification token, the mailbox owner's initial profile and password,
/// and what they accepted: the terms in the displayed version and language, and optionally marketing consent.
/// </summary>
public sealed record VerifyEmailRequest(
    string? Token,
    string? DisplayName,
    string? Password,
    bool? AcceptTerms,
    string? TermsVersion,
    string? Locale,
    bool? MarketingConsent,
    string? MarketingConsentVersion)
{
    /// <summary>The use case's command; only the display name is trimmed (a password and a version are taken as sent).</summary>
    public VerifyEmailCommand ToCommand() =>
        new(Token, DisplayName?.Trim(), Password, AcceptTerms, TermsVersion, Locale, MarketingConsent, MarketingConsentVersion);

    public override string ToString() => $"{nameof(VerifyEmailRequest)} {{ redacted }}";
}

public sealed record EmailRequest(string? Email, string? Locale)
{
    public override string ToString() => $"{nameof(EmailRequest)} {{ redacted }}";
}

public sealed record AcknowledgedResponse(string Message);

public sealed record CsrfTokenResponse(string Token)
{
    public override string ToString() => $"{nameof(CsrfTokenResponse)} {{ redacted }}";
}

/// <summary>
/// The I01-T01 Identity routes under /api/v1 (GetBusinessCsrf, Register, VerifyEmail, ResendVerification). All are
/// public (anonymous) yet CSRF-protected mutations (the pipeline's CsrfProtectionMiddleware: HTTPS, exact Origin,
/// <c>X-CSRF-Token</c>), rate limited per client address (per replica for all four; the three mutations also consume a
/// shared quota across replicas, ADR-015 Amendment A6), and enumeration-safe: Register and ResendVerification
/// always answer with the same localized acknowledgement, which never contains an account id, token, existence or
/// confirmation state. Since I02 the business session routes are mapped here too (<see cref="SessionEndpoints"/>); no
/// route creates a workspace.
/// </summary>
public sealed class IdentityEndpoints : IEndpointModule
{
    public const string RateLimitSection = "Identity:RateLimits";

    /// <summary>
    /// The request-body limit of the four anonymous bootstrap mutations, in bytes as received (SEC-BOOTSTRAP-01, OD-B-1):
    /// 1.58× the largest legitimate body (VerifyEmail, every unit escaped) and equal to the portal gateway's limit.
    /// </summary>
    public const long PublicBootstrapBodyLimit = 8_192;

    private static readonly ResourceManager Messages = new("DocRelay.Identity.Endpoints.Resources.IdentityMessages", typeof(IdentityEndpoints).Assembly);

    public string Name => "Identity";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var configuration = api.ServiceProvider.GetRequiredService<IConfiguration>();
        ClientRateLimit Limit(string operation, int permits, TimeSpan window) =>
            ClientRateLimit.From(configuration, $"{RateLimitSection}:{operation}", permits, window);

        var auth = api.MapGroup("/auth").AllowAnonymous();

        // Pre-authentication CSRF bootstrap: a cookie-bound antiforgery token (no-store, like every API response).
        // I02 issues a fresh token after sign-in, because the antiforgery token is bound to the authenticated user.
        // The token is bound to the current business session, if any (I02, ADR-015 A8.1): clients fetch a fresh one after
        // signing in and after signing out. Without a usable API key ring there is no token (503).
        auth.MapGet("/csrf", static (HttpContext http, IAntiforgery antiforgery, IApiKeyRingReadiness keyRing) =>
                keyRing.IsReady
                    ? Results.Ok(new CsrfTokenResponse(antiforgery.GetAndStoreTokens(http).RequestToken!))
                    : ApiProblem.Result(ErrorCodes.ServiceUnavailable))
            .RequireClientRateLimit("GetBusinessCsrf", Limit("GetBusinessCsrf", 30, TimeSpan.FromMinutes(1)));

        MapAccountMutations(auth, Limit);

        // Business sessions (I02): sign-in is anonymous; the session state and sign-out require the business session.
        var signIn = Limit("SignIn", 30, TimeSpan.FromMinutes(15));
        var account = Limit("SignInAccount", 50, TimeSpan.FromMinutes(15));
        var accountClient = Limit("SignInAccountClient", 10, TimeSpan.FromMinutes(15));
        SessionEndpoints.MapSignIn(auth, signIn, new SignInQuota(account.PermitLimit, account.Window),
            new SignInQuota(accountClient.PermitLimit, accountClient.Window));
        SessionEndpoints.MapSessionState(api, Limit("GetSignInState", 120, TimeSpan.FromMinutes(1)));

        // I04 (ADR-015 A11): the second sign-in step, step-up, MFA enrolment and removal, and the user's own sessions.
        MfaEndpoints.Map(api, auth, Limit);
    }

    /// <summary>The three anonymous mutations: per-replica limit first, then the shared per-client quota (same numbers).</summary>
    private static void MapAccountMutations(RouteGroupBuilder auth, Func<string, int, TimeSpan, ClientRateLimit> limit)
    {
        var register = limit("Register", 5, TimeSpan.FromMinutes(15));
        auth.MapPost("/register", static async (RegisterRequest body, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
                (await dispatcher.SendAsync(new RegisterCommand(body.Email?.Trim(), body.Locale), ct).ConfigureAwait(false))
                    .ToHttpResult(_ => TypedResults.Ok(Acknowledged(http))))
            .WithRequestBodyLimit(PublicBootstrapBodyLimit)
            .RequireClientRateLimit("Register", register)
            .RequireSharedClientQuota(RequestQuotaOperation.Register, register);

        var verify = limit("VerifyEmail", 10, TimeSpan.FromMinutes(1));
        auth.MapPost("/email/verify", static async (VerifyEmailRequest body, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
            {
                var result = await dispatcher.SendAsync(body.ToCommand(), ct).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    AdmissionRefusal.Mark(http, result.Error);
                }

                return result.ToHttpResult(static _ => TypedResults.NoContent());
            })
            .WithRequestBodyLimit(PublicBootstrapBodyLimit)
            .RequireClientRateLimit("VerifyEmail", verify)
            .RequireSharedClientQuota(RequestQuotaOperation.VerifyEmail, verify);

        var resend = limit("ResendVerification", 5, TimeSpan.FromMinutes(15));
        auth.MapPost("/email/resend", static async (EmailRequest body, HttpContext http, IDispatcher dispatcher, CancellationToken ct) =>
                (await dispatcher.SendAsync(new ResendVerificationCommand(body.Email?.Trim(), body.Locale), ct).ConfigureAwait(false))
                    .ToHttpResult(_ => TypedResults.Ok(Acknowledged(http))))
            .WithRequestBodyLimit(PublicBootstrapBodyLimit)
            .RequireClientRateLimit("ResendVerification", resend)
            .RequireSharedClientQuota(RequestQuotaOperation.ResendVerification, resend);
    }

    /// <summary>The generic acknowledgement in the negotiated request language (independent of any account).</summary>
    public static AcknowledgedResponse Acknowledged(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        return new AcknowledgedResponse(Messages.GetString("VerificationAcknowledged", ApiLanguage.Resolve(http.Request))
            ?? throw new InvalidOperationException("Missing resource VerificationAcknowledged."));
    }

    public static string? Message(string key, System.Globalization.CultureInfo culture) => Messages.GetString(key, culture);
}
