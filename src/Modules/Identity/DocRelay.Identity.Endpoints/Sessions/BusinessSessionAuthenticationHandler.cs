using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Application.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>
/// The business authentication scheme (I02, ADR-015 A8.1; owner decision Q2): a native ASP.NET Core authentication handler
/// in the existing pipeline. It only authenticates: the protected handle from <see cref="BusinessSessionCookie"/> is
/// validated against the database on every request (<see cref="ISessionValidator"/>; no cache, database clock). A missing,
/// forged or invalid session is anonymous; a database fault propagates (the request fails, it is never anonymous). The
/// principal carries exactly <c>sub</c>, <c>docrelay:aud=business</c> and <c>docrelay:sid</c>. A cookie presented while
/// the API key ring is not usable fails authentication and is answered 503 where a session is required. Challenge and forbid
/// write 401 <c>AUTH_REQUIRED</c> / 403 <c>FORBIDDEN</c> Problem Details themselves: the API never redirects.
/// The framework cookie handler's session store is not used: it reuses a presented session key at sign-in (A8.1).
/// </summary>
public sealed partial class BusinessSessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "DocRelay.Business";

    /// <summary>The validated session's absolute expiry, for the session-state endpoint (no second lookup).</summary>
    public const string ExpiresAtItem = "docrelay:expires_at";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.ContainsKey(BusinessSessionCookie.Name))
        {
            return AuthenticateResult.NoResult();
        }

        // Without a usable key ring the cookie cannot be read; the ring is not touched (a non-generating replica would
        // otherwise fail inside the framework). The request is neither authenticated nor "no session": see ApiKeyRingUnavailable.
        if (!Context.RequestServices.GetRequiredService<IApiKeyRingReadiness>().IsReady)
        {
            ApiKeyRingUnavailable.Mark(Context);
            LogRejected(Logger, "key_ring_unavailable");
            return AuthenticateResult.Fail("The API key ring is not available.");
        }

        var handle = Context.RequestServices.GetRequiredService<BusinessSessionCookie>().ReadHandle(Request);
        if (handle is null)
        {
            LogRejected(Logger, "cookie_invalid");
            return AuthenticateResult.NoResult();
        }

        var session = await Context.RequestServices.GetRequiredService<ISessionValidator>()
            .ValidateAsync(handle, Context.RequestAborted).ConfigureAwait(false);
        if (session is null)
        {
            LogRejected(Logger, "session_invalid");
            return AuthenticateResult.NoResult();
        }

        var identity = new ClaimsIdentity(
        [
            new Claim(ActorClaims.Subject, session.AccountId.ToString("D")),
            new Claim(ActorClaims.Audience, "business"),
            new Claim(ActorClaims.Session, session.SessionId.ToString("D")),
        ], SchemeName, ActorClaims.Subject, null);
        var properties = new AuthenticationProperties();
        properties.Items[ExpiresAtItem] = session.ExpiresAt.ToString("O", CultureInfo.InvariantCulture);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), properties, SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) => ApiProblem.WriteAsync(Context, Error.AuthRequired);

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) => ApiProblem.WriteAsync(Context, Error.Forbidden);

    [LoggerMessage(EventId = 44005, Level = LogLevel.Debug, Message = "A business session cookie was not accepted ({Reason})")]
    private static partial void LogRejected(ILogger logger, string reason);
}

public static class BusinessSessionAuthentication
{
    /// <summary>The business scheme as the API's default authentication scheme (called by the API host only).</summary>
    public static IServiceCollection AddBusinessSessionAuthentication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<BusinessSessionCookie>();
        services.AddSingleton<MfaChallengeCookie>();
        services.RemoveAll<IMfaSecretProtector>();
        services.AddScoped<IMfaSecretProtector, MfaSecretProtector>(); // I04: TOTP secrets under the API ring
        services.AddAuthentication(BusinessSessionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, BusinessSessionAuthenticationHandler>(BusinessSessionAuthenticationHandler.SchemeName, null);
        return services;
    }
}
