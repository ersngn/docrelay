using System.Globalization;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Endpoints.Security;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Domain.Mfa;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>OpenAPI <c>MfaCode</c>.</summary>
public sealed record MfaCodeRequest(Guid? ChallengeId, string? Code)
{
    public override string ToString() => $"{nameof(MfaCodeRequest)} {{ redacted }}";
}

/// <summary>OpenAPI <c>MfaConfirm</c>.</summary>
public sealed record MfaConfirmRequest(Guid? SetupId, string? Code)
{
    public override string ToString() => $"{nameof(MfaConfirmRequest)} {{ redacted }}";
}

/// <summary>OpenAPI <c>DisableMfaRequest</c>.</summary>
public sealed record DisableMfaRequest(string? Code)
{
    public override string ToString() => $"{nameof(DisableMfaRequest)} {{ redacted }}";
}

/// <summary>OpenAPI <c>StepUpRequest</c> (CR-I04-01).</summary>
public sealed record StepUpRequest(string? Action, Guid? ResourceId, string? Password, string? MfaCode)
{
    public override string ToString() => $"{nameof(StepUpRequest)} {{ redacted }}";
}

/// <summary>OpenAPI <c>AuthResult</c> with a challenge.</summary>
public sealed record SecondFactorResponse(string State, Guid ChallengeId);

/// <summary>OpenAPI <c>MfaSetup</c>.</summary>
public sealed record MfaSetupResponse(Guid SetupId, string OtpAuthUri, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(MfaSetupResponse)} {{ {SetupId}, redacted }}";
}

/// <summary>OpenAPI <c>RecoveryCodes</c>.</summary>
public sealed record RecoveryCodesResponse(IReadOnlyList<string> Codes)
{
    public override string ToString() => $"{nameof(RecoveryCodesResponse)} {{ redacted }}";
}

/// <summary>OpenAPI <c>StepUpResult</c> (CR-I04-01).</summary>
public sealed record StepUpResponse(string Action, DateTimeOffset ExpiresAt);

/// <summary>OpenAPI <c>SessionView</c> and <c>SessionViewPage</c>.</summary>
public sealed record SessionResponse(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool Current);

public sealed record SessionPageResponse(IReadOnlyList<SessionResponse> Items, string? NextCursor)
{
    public override string ToString() => $"{nameof(SessionPageResponse)} {{ {Items.Count} items, redacted }}";
}

/// <summary>OpenAPI <c>MfaStatus</c> (CR-I04-01).</summary>
public sealed record MfaStatusResponse(bool Enabled);

/// <summary>
/// The I04 routes (design §5, ADR-015 A11, CR-I04-01): <c>POST /auth/mfa/verify</c> (anonymous, CSRF, per-replica limit
/// and the shared per-client quota) and the signed-in user's own <c>/me</c> routes (business audience; CSRF on every
/// mutation). Cookies are appended only after the use case's verified commit; every response is <c>no-store</c> (API
/// default). Rate-limited outcomes answer the canonical <c>429 RATE_LIMITED</c> with <c>Retry-After</c>.
/// </summary>
public static partial class MfaEndpoints
{
    public static void Map(IEndpointRouteBuilder api, RouteGroupBuilder anonymousAuth, Func<string, int, TimeSpan, ClientRateLimit> limit)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(anonymousAuth);
        ArgumentNullException.ThrowIfNull(limit);
        var verify = limit("VerifySignInMfa", 20, TimeSpan.FromMinutes(15));
        anonymousAuth.MapPost("/mfa/verify", VerifyAsync)
            .WithRequestBodyLimit(IdentityEndpoints.PublicBootstrapBodyLimit)
            .RequireClientRateLimit("VerifySignInMfa", verify)
            .RequireSharedClientQuota(RequestQuotaOperation.MfaVerify, verify);

        var me = api.MapGroup("/me");
        var reads = limit("OwnSecurityReads", 120, TimeSpan.FromMinutes(1));
        var writes = limit("OwnSecurityWrites", 30, TimeSpan.FromMinutes(1));
        me.MapGet("/sessions", OwnSessionEndpoints.ListAsync).RequireClientRateLimit("ListSessions", reads);
        me.MapDelete("/sessions/{sessionId:guid}", OwnSessionEndpoints.RevokeAsync).RequireClientRateLimit("RevokeSession", writes);
        me.MapGet("/mfa", OwnSessionEndpoints.StatusAsync).RequireClientRateLimit("GetMfaStatus", reads);
        me.MapPost("/step-up", StepUpAsync).RequireClientRateLimit("StepUp", writes)
            .WithMetadata(new SessionQuotaLimit(limit("StepUpSession", 10, TimeSpan.FromMinutes(15))));
        me.MapPost("/mfa/setup", BeginSetupAsync).RequireStepUp(StepUpActions.MfaSetup).RequireClientRateLimit("BeginMfaSetup", writes);
        me.MapPost("/mfa/confirm", ConfirmAsync).RequireClientRateLimit("ConfirmMfa", writes)
            .WithMetadata(new SessionQuotaLimit(limit("MfaConfirmSession", 10, TimeSpan.FromMinutes(15))));
        me.MapPost("/mfa/disable", DisableAsync).RequireStepUp(StepUpActions.MfaDisable).RequireClientRateLimit("DisableMfa", writes);
    }

    private static async Task<IResult> VerifyAsync(MfaCodeRequest body, HttpContext http, IDispatcher dispatcher, IApiKeyRingReadiness keyRing, CancellationToken ct)
    {
        if (!keyRing.IsReady)
        {
            return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
        }

        var binding = http.RequestServices.GetRequiredService<MfaChallengeCookie>().ReadSecret(http.Request);
        var result = await dispatcher.SendAsync(new VerifySignInMfaCommand(body.ChallengeId, body.Code, binding, OwnSession.Presented(http)), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error);
            if (ReferenceEquals(result.Error, MfaErrors.SignInEnded))
            {
                MfaChallengeCookie.Delete(http.Response); // a terminal failure ends the challenge (CK-1); the body is the same 401
            }

            return result.ToHttpResult(static _ => TypedResults.NoContent());
        }

        if (OwnSession.Limited(http, result.Value.RetryAfter) is { } limited)
        {
            return limited;
        }

        var session = OwnSession.AppendCookie(http, result.Value.Value!);
        MfaChallengeCookie.Delete(http.Response);
        var logger = OwnSession.Logger(http);
        LogSecondFactorVerified(logger, session);
        return TypedResults.Ok(AuthResultResponse.Authenticated);
    }

    private static async Task<IResult> StepUpAsync(StepUpRequest body, HttpContext http, IDispatcher dispatcher, IApiKeyRingReadiness keyRing, CancellationToken ct)
    {
        if (!keyRing.IsReady)
        {
            return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
        }

        var result = await dispatcher.SendAsync(new StepUpCommand(OwnSession.Id(http), OwnSession.Account(http), body.Action, body.ResourceId, body.Password,
            body.MfaCode, OwnSession.Quota(http)), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error);
            return result.ToHttpResult(static _ => TypedResults.NoContent());
        }

        return OwnSession.Limited(http, result.Value.RetryAfter)
               ?? TypedResults.Ok(new StepUpResponse(result.Value.Value!.Action, result.Value.Value.ExpiresAt));
    }

    private static async Task<IResult> BeginSetupAsync(HttpContext http, IDispatcher dispatcher, IApiKeyRingReadiness keyRing, CancellationToken ct)
    {
        if (!keyRing.IsReady)
        {
            return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
        }

        var result = await dispatcher.SendAsync(new BeginMfaSetupCommand(OwnSession.Id(http), OwnSession.Account(http)), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error);
        }

        return result.ToHttpResult(static s => TypedResults.Ok(new MfaSetupResponse(s.SetupId, s.OtpAuthUri, s.ExpiresAt)));
    }

    private static async Task<IResult> ConfirmAsync(MfaConfirmRequest body, HttpContext http, IDispatcher dispatcher, IApiKeyRingReadiness keyRing, CancellationToken ct)
    {
        if (!keyRing.IsReady)
        {
            return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
        }

        var result = await dispatcher.SendAsync(new ConfirmMfaCommand(OwnSession.Id(http), OwnSession.Account(http), body.SetupId, body.Code,
            OwnSession.Quota(http)), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error);
            return result.ToHttpResult(static _ => TypedResults.NoContent());
        }

        if (OwnSession.Limited(http, result.Value.RetryAfter) is { } limited)
        {
            return limited;
        }

        var confirmed = result.Value.Value!;
        var session = OwnSession.AppendCookie(http, confirmed.Session);
        var logger = OwnSession.Logger(http);
        LogMfaEnabled(logger, session);
        return TypedResults.Ok(new RecoveryCodesResponse(confirmed.RecoveryCodes));
    }

    private static async Task<IResult> DisableAsync(DisableMfaRequest body, HttpContext http, IDispatcher dispatcher, IApiKeyRingReadiness keyRing, CancellationToken ct)
    {
        if (!keyRing.IsReady)
        {
            return ApiProblem.Result(ErrorCodes.ServiceUnavailable);
        }

        var result = await dispatcher.SendAsync(new DisableMfaCommand(OwnSession.Id(http), OwnSession.Account(http), body.Code), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error);
            return result.ToHttpResult(static _ => TypedResults.NoContent());
        }

        if (OwnSession.Limited(http, result.Value.RetryAfter) is { } limited)
        {
            return limited;
        }

        var session = OwnSession.AppendCookie(http, result.Value.Value!);
        var logger = OwnSession.Logger(http);
        LogMfaDisabled(logger, session);
        return TypedResults.NoContent();
    }

    [LoggerMessage(EventId = 44101, Level = LogLevel.Information, Message = "Business sign-in completed with a second factor (session {SessionId})")]
    private static partial void LogSecondFactorVerified(ILogger logger, Guid sessionId);

    [LoggerMessage(EventId = 44102, Level = LogLevel.Information, Message = "MFA enabled; other sessions revoked (session {SessionId})")]
    private static partial void LogMfaEnabled(ILogger logger, Guid sessionId);

    [LoggerMessage(EventId = 44103, Level = LogLevel.Information, Message = "MFA disabled; other sessions revoked (session {SessionId})")]
    private static partial void LogMfaDisabled(ILogger logger, Guid sessionId);
}

/// <summary>Endpoint metadata: the per-session quota of a <c>/me</c> operation (configured at the HTTP edge).</summary>
public sealed record SessionQuotaLimit(ClientRateLimit Limit);

/// <summary>The caller's own sessions and MFA status (I04 design §5.12, G-10).</summary>
public static class OwnSessionEndpoints
{
    public static async Task<IResult> ListAsync(HttpContext http, IDispatcher dispatcher, int? limit, string? cursor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(dispatcher);
        var badCursor = cursor is { Length: 0 or > PageRequest.MaxCursorLength };
        var page = new PageRequest(limit ?? PageRequest.DefaultLimit, cursor);
        if (badCursor || page.Limit is < 1 or > PageRequest.MaxLimit)
        {
            return ApiProblem.Result(Error.Validation([new FieldError(badCursor ? "cursor" : "limit", FieldErrorCodes.OutOfRange)]));
        }

        var result = await dispatcher.QueryAsync(new ListSessionsQuery(OwnSession.Id(http), OwnSession.Account(http), page), ct).ConfigureAwait(false);
        return result.ToHttpResult(static p => TypedResults.Ok(new SessionPageResponse(
            [.. p.Items.Select(static s => new SessionResponse(s.Id, s.CreatedAt, s.ExpiresAt, s.Current))], p.NextCursor)));
    }

    public static async Task<IResult> RevokeAsync(Guid sessionId, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(dispatcher);
        var result = await dispatcher.SendAsync(new RevokeSessionCommand(OwnSession.Id(http), OwnSession.Account(http), sessionId), ct).ConfigureAwait(false);
        if (result.IsSuccess && result.Value)
        {
            BusinessSessionCookie.Delete(http.Response);
        }
        else if (!result.IsSuccess)
        {
            AdmissionRefusal.Mark(http, result.Error);
        }

        return result.ToHttpResult(static _ => TypedResults.NoContent());
    }

    public static async Task<IResult> StatusAsync(HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(dispatcher);
        return (await dispatcher.QueryAsync(new GetMfaStatusQuery(OwnSession.Id(http), OwnSession.Account(http)), ct).ConfigureAwait(false))
            .ToHttpResult(static enabled => TypedResults.Ok(new MfaStatusResponse(enabled)));
    }
}

/// <summary>Request helpers of the I04 routes: the validated principal's session and account, cookies and the canonical 429.</summary>
internal static class OwnSession
{
    /// <summary>The validated business session of this request (server-established).</summary>
    public static Guid Id(HttpContext http) => Guid.TryParse(http.User.FindFirst(ActorClaims.Session)?.Value, out var id) ? id : Guid.Empty;

    public static Guid Account(HttpContext http) => Guid.TryParse(http.User.FindFirst(ActorClaims.Subject)?.Value, out var id) ? id : Guid.Empty;

    public static Guid? Presented(HttpContext http) =>
        http.User.FindFirst(ActorClaims.Audience)?.Value == "business" && Id(http) is var id && id != Guid.Empty ? id : null;

    public static SessionQuota Quota(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<SessionQuotaLimit>() is { } q
            ? new SessionQuota(q.Limit.PermitLimit, q.Limit.Window)
            : throw new InvalidOperationException("The endpoint has no per-session quota.");

    /// <summary>Appends the business cookie of a new session (only after the verified commit) and returns its id.</summary>
    public static Guid AppendCookie(HttpContext http, CreatedSession session)
    {
        http.RequestServices.GetRequiredService<BusinessSessionCookie>().Append(http.Response, session.Handle, session.Persistent ? session.ExpiresAt : null);
        return session.SessionId;
    }

    /// <summary>The canonical 429 with <c>Retry-After</c> in whole seconds, or null.</summary>
    public static IResult? Limited(HttpContext http, TimeSpan? retryAfter)
    {
        if (retryAfter is not { } wait)
        {
            return null;
        }

        http.Response.Headers.RetryAfter = ((long)Math.Ceiling(Math.Max(1, wait.TotalSeconds))).ToString(CultureInfo.InvariantCulture);
        return ApiProblem.Result(ErrorCodes.RateLimited);
    }

    public static ILogger Logger(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MfaEndpoints).FullName!);
}
