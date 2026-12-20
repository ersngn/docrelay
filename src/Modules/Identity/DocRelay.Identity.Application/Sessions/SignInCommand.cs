using DocRelay.BuildingBlocks.Application.Cqrs;

namespace DocRelay.Identity.Application.Sessions;

/// <summary>A quota of one account partition: permits per window (configured at the HTTP edge).</summary>
public sealed record SignInQuota(int PermitLimit, TimeSpan Window);

/// <summary>
/// Sign in (I02, ADR-015 A8). <see cref="Email"/>, <see cref="Password"/> and <see cref="RememberMe"/> come from the
/// request body; everything else is server-established at the HTTP edge: the client partition (trusted address rules of
/// A6.5), the id of a business session the request already carried (to revoke it: rotation), and the account quotas.
/// </summary>
public sealed record SignInCommand(
    string? Email,
    string? Password,
    bool RememberMe,
    string ClientPartition,
    Guid? PresentedSessionId,
    SignInQuota AccountQuota,
    SignInQuota AccountClientQuota) : ICommand<SignInOutcome>, IPublicRequest
{
    public override string ToString() => $"{nameof(SignInCommand)} {{ values redacted }}";
}

public enum SignInStatus
{
    SignedIn,
    InvalidCredentials,
    RateLimited,
    Unavailable,

    /// <summary>I04: the password verified for an account with MFA active; a challenge was issued, no session.</summary>
    SecondFactorRequired,
}

/// <summary>An issued second-factor challenge (I04 design §5.6): its id, the cookie's binding secret and its expiry.</summary>
public sealed record IssuedChallenge(Guid ChallengeId, byte[] BindingSecret, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(IssuedChallenge)} {{ {ChallengeId}, redacted }}";
}

/// <summary>
/// The result of a sign-in attempt. Every refusal is <see cref="SignInStatus.InvalidCredentials"/>: the reason (unknown
/// email, wrong password, pending account) is never distinguished. An account with MFA active gets a challenge (I04).
/// </summary>
public sealed record SignInOutcome(SignInStatus Status, CreatedSession? Session, TimeSpan RetryAfter, IssuedChallenge? Challenge)
{
    public static SignInOutcome Refused() => new(SignInStatus.InvalidCredentials, null, TimeSpan.Zero, null);

    public static SignInOutcome Limited(TimeSpan retryAfter) => new(SignInStatus.RateLimited, null, retryAfter, null);

    public static SignInOutcome Unavailable { get; } = new(SignInStatus.Unavailable, null, TimeSpan.Zero, null);

    public static SignInOutcome SignedIn(CreatedSession session) => new(SignInStatus.SignedIn, session, TimeSpan.Zero, null);

    public static SignInOutcome SecondFactor(IssuedChallenge challenge) => new(SignInStatus.SecondFactorRequired, null, TimeSpan.Zero, challenge);
}
