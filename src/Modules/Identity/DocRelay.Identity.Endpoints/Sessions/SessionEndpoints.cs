using System.Globalization;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Application.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>Sign-in request (OpenAPI <c>LoginRequest</c>).</summary>
public sealed record SignInRequest(string? Email, string? Password, bool? RememberMe)
{
    public override string ToString() => $"{nameof(SignInRequest)} {{ redacted }}";
}

/// <summary>Sign-in response (OpenAPI <c>AuthResult</c>): <c>authenticated</c>, or since I04 <c>mfa_required</c> with a challenge.</summary>
public sealed record AuthResultResponse(string State)
{
    public static AuthResultResponse Authenticated { get; } = new("authenticated");
}

/// <summary>The current session (OpenAPI <c>SignInState</c>): the caller's own id and the absolute expiry only.</summary>
public sealed record SignInStateResponse(Guid UserId, DateTimeOffset ExpiresAt);

/// <summary>
/// The business session routes (I02, ADR-015 A8; design note I02 §4.2, §4.10, §4.11):
/// <list type="bullet">
/// <item><c>POST /auth/session</c> (anonymous, CSRF): per-replica limit and shared client quota, then the use case; the
/// cookie is appended only after the session's confirmed commit.</item>
/// <item><c>DELETE /auth/session</c> and <c>GET /auth/session</c>: mapped outside the anonymous group (an anonymous group
/// would override endpoint authorization), so the pipeline requires an authenticated caller; business audience only.</item>
/// </list>
/// </summary>
public static partial class SessionEndpoints
{
    public static void MapSignIn(RouteGroupBuilder anonymousAuth, ClientRateLimit signIn, SignInQuota accountQuota, SignInQuota accountClientQuota)
    {
        ArgumentNullException.ThrowIfNull(anonymousAuth);
        anonymousAuth.MapPost("/session", async (SignInRequest body, HttpContext http, IDispatcher dispatcher, IApiKeyRingReadiness keyRing, CancellationToken ct) =>
            {
                if (!keyRing.IsReady)
                {
                    return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
                }

                var command = new SignInCommand(body.Email?.Trim(), body.Password, body.RememberMe == true, ApiRateLimiting.ClientPartition(http),
                    PresentedSession(http), accountQuota, accountClientQuota);
                var result = await dispatcher.SendAsync(command, ct).ConfigureAwait(false);
                return result.IsSuccess ? Respond(http, result.Value) : result.ToHttpResult(static _ => TypedResults.NoContent());
            })
            .WithRequestBodyLimit(IdentityEndpoints.PublicBootstrapBodyLimit)
            .RequireClientRateLimit("SignIn", signIn)
            .RequireSharedClientQuota(RequestQuotaOperation.SignIn, signIn);
    }

    public static void MapSessionState(IEndpointRouteBuilder api, ClientRateLimit stateLimit)
    {
        ArgumentNullException.ThrowIfNull(api);
        // A separate, non-anonymous /auth group: the anonymous group's metadata would override endpoint authorization.
        var authenticated = api.MapGroup("/auth");
        authenticated.MapDelete("/session", SignOutAsync);
        authenticated.MapGet("/session", GetStateAsync).RequireClientRateLimit("GetSignInState", stateLimit);
    }

    private static async Task<IResult> SignOutAsync(HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        var account = Guid.TryParse(http.User.FindFirst(ActorClaims.Subject)?.Value, out var subject) ? subject : Guid.Empty;
        var result = await dispatcher.SendAsync(new SignOutCommand(SessionId(http) ?? Guid.Empty, account), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error); // refused: 429, the cookie stays and nothing was revoked
            return result.ToHttpResult(static _ => TypedResults.NoContent());
        }

        BusinessSessionCookie.Delete(http.Response);
        var logger = Logger(http);
        var revoked = result.Value;
        LogSignedOut(logger, revoked);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> GetStateAsync(HttpContext http, ICurrentActor actor)
    {
        var authenticated = await http.AuthenticateAsync(BusinessSessionAuthenticationHandler.SchemeName).ConfigureAwait(false);
        string? expires = null;
        _ = authenticated.Properties?.Items.TryGetValue(BusinessSessionAuthenticationHandler.ExpiresAtItem, out expires);
        return actor is { IsAuthenticated: true, Audience: ActorAudience.Business, SubjectId: { } subject }
               && Guid.TryParse(subject, out var userId)
               && DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            ? Results.Ok(new SignInStateResponse(userId, expiresAt))
            : ApiProblem.Result(Error.Forbidden);
    }

    private static IResult Respond(HttpContext http, SignInOutcome outcome)
    {
        var logger = Logger(http);
        switch (outcome.Status)
        {
            case SignInStatus.SignedIn:
                var session = outcome.Session!;
                http.RequestServices.GetRequiredService<BusinessSessionCookie>()
                    .Append(http.Response, session.Handle, session.Persistent ? session.ExpiresAt : null);
                LogSignedIn(logger, session.SessionId);
                return TypedResults.Ok(AuthResultResponse.Authenticated);
            case SignInStatus.SecondFactorRequired:
                var challenge = outcome.Challenge!;
                http.RequestServices.GetRequiredService<MfaChallengeCookie>().Append(http.Response, challenge.BindingSecret, MfaLifetimes.Challenge);
                LogSecondFactorRequired(logger);
                return TypedResults.Ok(new SecondFactorResponse("mfa_required", challenge.ChallengeId));
            case SignInStatus.InvalidCredentials:
                LogRefused(logger);
                return ApiProblem.Result(ErrorCodes.InvalidCredentials);
            case SignInStatus.RateLimited:
                http.Response.Headers.RetryAfter = ((long)Math.Ceiling(outcome.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return ApiProblem.Result(ErrorCodes.RateLimited);
            default:
                return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
        }
    }

    /// <summary>The id of the business session this request carries (validated by the handler), if any.</summary>
    private static Guid? PresentedSession(HttpContext http) =>
        http.User.FindFirst(ActorClaims.Audience)?.Value == "business" ? SessionId(http) : null;

    private static Guid? SessionId(HttpContext http) =>
        Guid.TryParse(http.User.FindFirst(ActorClaims.Session)?.Value, out var id) ? id : null;

    private static ILogger Logger(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SessionEndpoints).FullName!);

    [LoggerMessage(EventId = 44001, Level = LogLevel.Information, Message = "Business sign-in succeeded (session {SessionId})")]
    private static partial void LogSignedIn(ILogger logger, Guid sessionId);

    [LoggerMessage(EventId = 44002, Level = LogLevel.Information, Message = "Business sign-in refused (invalid credentials)")]
    private static partial void LogRefused(ILogger logger);

    [LoggerMessage(EventId = 44003, Level = LogLevel.Information, Message = "Business sign-in needs a second factor (challenge issued)")]
    private static partial void LogSecondFactorRequired(ILogger logger);

    [LoggerMessage(EventId = 44004, Level = LogLevel.Information, Message = "Business session signed out (revoked by this request: {Revoked})")]
    private static partial void LogSignedOut(ILogger logger, bool revoked);
}
