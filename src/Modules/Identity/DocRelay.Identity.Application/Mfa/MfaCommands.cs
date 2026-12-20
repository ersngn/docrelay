using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Sessions;

namespace DocRelay.Identity.Application.Mfa;

/// <summary>A per-session quota (configured at the HTTP edge): permits per window.</summary>
public sealed record SessionQuota(int PermitLimit, TimeSpan Window);

/// <summary>
/// The outcome of an I04 operation that may be rate limited (canonical 429 with <c>Retry-After</c>, I04 design §5.8):
/// either a value or a wait. Every other refusal is an <see cref="Error"/> of the result.
/// </summary>
public sealed record Limitable<T>(T? Value, TimeSpan? RetryAfter)
{
#pragma warning disable CA1000 // the outcome type's own factories, like Result<T>
    public static Limitable<T> Of(T value) => new(value, null);

    public static Limitable<T> Limited(TimeSpan retryAfter) => new(default, retryAfter);
#pragma warning restore CA1000

    public override string ToString() => $"{nameof(Limitable<T>)} {{ redacted }}";
}

/// <summary>The second step of sign-in (anonymous; <c>verifySignInMfa</c>).</summary>
/// <param name="BindingSecret">The secret of the <c>__Host-dr-mfa</c> cookie, server-read at the HTTP edge; null without it.</param>
/// <param name="PresentedSessionId">A business session the request already carries (revoked on success).</param>
public sealed record VerifySignInMfaCommand(Guid? ChallengeId, string? Code, byte[]? BindingSecret, Guid? PresentedSessionId)
    : ICommand<Limitable<CreatedSession>>, IPublicRequest
{
    public override string ToString() => $"{nameof(VerifySignInMfaCommand)} {{ values redacted }}";
}

/// <summary>A new MFA setup: the Key URI is returned once.</summary>
public sealed record MfaSetupView(Guid SetupId, string OtpAuthUri, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(MfaSetupView)} {{ {SetupId}, redacted }}";
}

/// <summary>MFA confirmed: the ten recovery codes (shown once) and the replacement session.</summary>
public sealed record ConfirmedMfa(IReadOnlyList<string> RecoveryCodes, CreatedSession Session)
{
    public override string ToString() => $"{nameof(ConfirmedMfa)} {{ redacted }}";
}

/// <summary>A step-up grant.</summary>
public sealed record StepUpGranted(string Action, DateTimeOffset ExpiresAt);

/// <summary>The caller's session list page.</summary>
public sealed record SessionView(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool Current);

/// <summary>Commands and queries of the signed-in business user about their own account and sessions. The session and the
/// account come from the validated principal (server-established), never from the request body.</summary>
public interface IOwnSessionRequest
{
    Guid SessionId { get; }

    Guid AccountId { get; }
}

public sealed record BeginMfaSetupCommand(Guid SessionId, Guid AccountId) : ICommand<MfaSetupView>, IOwnSessionRequest;

public sealed record ConfirmMfaCommand(Guid SessionId, Guid AccountId, Guid? SetupId, string? Code, SessionQuota Quota)
    : ICommand<Limitable<ConfirmedMfa>>, IOwnSessionRequest
{
    public override string ToString() => $"{nameof(ConfirmMfaCommand)} {{ values redacted }}";
}

public sealed record DisableMfaCommand(Guid SessionId, Guid AccountId, string? Code) : ICommand<Limitable<CreatedSession>>, IOwnSessionRequest
{
    public override string ToString() => $"{nameof(DisableMfaCommand)} {{ values redacted }}";
}

public sealed record StepUpCommand(
    Guid SessionId, Guid AccountId, string? Action, Guid? ResourceId, string? Password, string? MfaCode, SessionQuota Quota)
    : ICommand<Limitable<StepUpGranted>>, IOwnSessionRequest
{
    public override string ToString() => $"{nameof(StepUpCommand)} {{ values redacted }}";
}

/// <summary>Revoke one of the caller's own sessions; the value is true when it was the current one.</summary>
public sealed record RevokeSessionCommand(Guid SessionId, Guid AccountId, Guid TargetSessionId) : ICommand<bool>, IOwnSessionRequest;

public sealed record ListSessionsQuery(Guid SessionId, Guid AccountId, PageRequest Page) : IQuery<Page<SessionView>>, IOwnSessionRequest;

public sealed record GetMfaStatusQuery(Guid SessionId, Guid AccountId) : IQuery<bool>, IOwnSessionRequest;

/// <summary>
/// Only a business actor, only for its own validated session and account (I04 design §5.12; audiences stay separate).
/// </summary>
public sealed class OwnSessionAuthorizer<TRequest> : IRequestAuthorizer<TRequest>
    where TRequest : IOwnSessionRequest
{
    public Task<AuthorizationDecision> AuthorizeAsync(TRequest request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var own = actor is { IsAuthenticated: true, Audience: ActorAudience.Business }
                  && Guid.TryParse(actor.SubjectId, out var subject) && subject == request.AccountId && subject != Guid.Empty
                  && request.SessionId != Guid.Empty;
        return Task.FromResult(own ? AuthorizationDecision.Allow() : AuthorizationDecision.Deny(Error.Forbidden));
    }
}

/// <summary>The I04 public errors (I04 design §5, G-4).</summary>
public static class MfaErrors
{
    /// <summary>One combined error for any wrong password or code: never which factor failed.</summary>
    public static Error InvalidCredentials { get; } =
        new(ErrorCodes.DomainValidationFailed, [new FieldError("credentials", FieldErrorCodes.Invalid)]);

    public static Error SignInRefused { get; } = new(ErrorCodes.InvalidCredentials);

    /// <summary>The same answer as <see cref="SignInRefused"/>, for a challenge that can no longer succeed (the endpoint deletes its cookie).</summary>
    public static Error SignInEnded { get; } = new(ErrorCodes.InvalidCredentials);

    public static Error StepUpRequired { get; } = new(ErrorCodes.StepUpRequired);

    public static Error StateConflict { get; } = new(ErrorCodes.StateConflict);

    public static Error Unavailable { get; } = new(ErrorCodes.ServiceUnavailable);

    public static Error Field(string field, string code) => Error.Validation([new FieldError(field, code)]);
}

/// <summary>The quota operations of I04 (consumed through <see cref="RequestQuota"/>).</summary>
public static class MfaQuotas
{
    public static RequestQuotaOperation StepUp => RequestQuotaOperation.StepUpSession;

    public static RequestQuotaOperation Confirm => RequestQuotaOperation.MfaConfirmSession;
}
