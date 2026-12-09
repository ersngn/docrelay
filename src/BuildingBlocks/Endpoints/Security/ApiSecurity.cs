using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DocRelay.BuildingBlocks.Endpoints.Security;

/// <summary>
/// Claim names the authentication stories (I02 business, A02 recipient, ADM-04 platform) must issue.
/// F03 adds no authentication scheme; without one every caller is anonymous.
/// </summary>
public static class ActorClaims
{
    public const string Subject = "sub";
    public const string Audience = "docrelay:aud";

    /// <summary>The business session id (I02): server-established, binds antiforgery tokens to one session.</summary>
    public const string Session = "docrelay:sid";

    public static ActorAudience ParseAudience(string? value) => value switch
    {
        "business" => ActorAudience.Business,
        "recipient" => ActorAudience.Recipient,
        "platform" => ActorAudience.Platform,
        _ => ActorAudience.None,
    };
}

/// <summary>The caller as established by the authentication middleware; never from request data.</summary>
public sealed class HttpCurrentActor(IHttpContextAccessor accessor) : ICurrentActor
{
    private System.Security.Claims.ClaimsPrincipal? User => accessor.HttpContext?.User;

    public bool IsAuthenticated => User?.Identity?.IsAuthenticated == true && Audience != ActorAudience.None && SubjectId is not null;

    public ActorAudience Audience => ActorClaims.ParseAudience(User?.FindFirst(ActorClaims.Audience)?.Value);

    public string? SubjectId => User?.FindFirst(ActorClaims.Subject)?.Value is { Length: > 0 } subject ? subject : null;
}

/// <summary>
/// API authorization failures are JSON Problem Details, never redirects (API Specification §1): the
/// scheme's challenge/forbid (for example a cookie scheme's login redirect) is never invoked.
/// </summary>
public sealed class ProblemAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizeResult);

        if (authorizeResult.Challenged)
        {
            // A presented session that could not be read for lack of the key ring is unverifiable, not absent (I02).
            return ApiProblem.WriteAsync(context, ApiKeyRingUnavailable.IsMarked(context) ? new Error(ErrorCodes.ServiceUnavailable) : Error.AuthRequired);
        }

        if (authorizeResult.Forbidden)
        {
            return ApiProblem.WriteAsync(context, Error.Forbidden);
        }

        return _default.HandleAsync(next, context, policy, authorizeResult);
    }
}

public sealed class CsrfOptions
{
    public const string SectionName = "Api:Csrf";
    public const string HeaderName = "X-CSRF-Token";
    public const string CookieName = "__Host-dr-csrf";

    /// <summary>Exact browser origins (scheme://host[:port]) allowed to mutate. Empty means every mutation fails closed.</summary>
    public IList<string> AllowedOrigins { get; } = [];
}

/// <summary>Endpoint metadata: this endpoint authenticates requests otherwise (provider webhook signature).</summary>
public sealed class CsrfExemptMetadata;

public static class CsrfEndpointConventions
{
    /// <summary>Only for endpoints that verify a provider signature instead (webhooks). Reviewed per use.</summary>
    public static TBuilder DisableCsrf<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Add(static b => b.Metadata.Add(new CsrfExemptMetadata()));
        return builder;
    }
}

/// <summary>
/// CSRF defence for every unsafe method on every endpoint unless it is explicitly exempt (API guide §1, API-04): HTTPS, an exact
/// <c>Origin</c> match and a valid antiforgery token in <c>X-CSRF-Token</c>. Any failure is 403
/// <c>CSRF_INVALID</c> before authorization or the handler runs, so nothing changes.
/// </summary>
public sealed class CsrfProtectionMiddleware(RequestDelegate next, IAntiforgery antiforgery, Microsoft.Extensions.Options.IOptions<CsrfOptions> options)
{
    private readonly HashSet<string> _origins = new(options.Value.AllowedOrigins.Select(Normalize).OfType<string>(), StringComparer.Ordinal);

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!RequiresCheck(context))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!context.Request.IsHttps
            || Normalize(context.Request.Headers.Origin.ToString()) is not { } origin
            || !_origins.Contains(origin)
            || !await antiforgery.IsRequestValidAsync(context).ConfigureAwait(false))
        {
            await ApiProblem.WriteAsync(context, new Error(ErrorCodes.CsrfInvalid)).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static bool RequiresCheck(HttpContext context)
    {
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method))
        {
            return false;
        }

        // Decided by endpoint metadata, never by the raw path: routing is case-insensitive, so a path prefix
        // test could be bypassed (e.g. /API/V1). Every unsafe endpoint is protected unless explicitly exempt.
        var endpoint = context.GetEndpoint();
        return endpoint is not null && endpoint.Metadata.GetMetadata<CsrfExemptMetadata>() is null;
    }

    private static string? Normalize(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || origin.Contains(',', StringComparison.Ordinal)
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }
}
