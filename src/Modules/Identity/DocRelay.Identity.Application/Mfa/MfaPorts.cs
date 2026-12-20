using DocRelay.Identity.Domain.Mfa;

namespace DocRelay.Identity.Application.Mfa;

/// <summary>The account row as read under its lock (I04 design §5.2): never the password hash.</summary>
public sealed record LockedAccount(Guid Id, string SecurityStamp, bool TwoFactorEnabled, bool EmailConfirmed, string NormalizedEmail, string Email)
{
    public override string ToString() => $"{nameof(LockedAccount)} {{ {Id}, redacted }}";
}

/// <summary>The account's authenticator: the ring-protected secret, the last accepted step and whether it is active.</summary>
public sealed record AuthenticatorState(byte[] ProtectedSecret, long LastUsedStep, bool Active)
{
    public override string ToString() => $"{nameof(AuthenticatorState)} {{ redacted }}";
}

/// <summary>A sign-in challenge as read under its lock.</summary>
public sealed record ChallengeState(
    Guid Id, Guid UserId, byte[] BindingHash, byte[] StampHash, bool RememberMe, Guid? ReplacedSessionId, DateTimeOffset ExpiresAt,
    int FailedAttempts, bool Consumed)
{
    public override string ToString() => $"{nameof(ChallengeState)} {{ {Id}, redacted }}";
}

/// <summary>A pending MFA setup.</summary>
public sealed record SetupState(Guid Id, Guid SessionId, byte[] ProtectedSecret, DateTimeOffset ExpiresAt, bool Live)
{
    public override string ToString() => $"{nameof(SetupState)} {{ {Id}, redacted }}";
}

/// <summary>A live recovery code's id and stored hash.</summary>
public sealed record StoredRecoveryCode(Guid Id, string Hash)
{
    public override string ToString() => $"{nameof(StoredRecoveryCode)} {{ {Id}, redacted }}";
}

/// <summary>One of the caller's valid sessions.</summary>
public sealed record SessionItem(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// The validity predicate of I04 design §5.7, evaluated by the store with these values and its configured idle timeout:
/// the account, the SHA-256 of its current security stamp (read under the account lock) and the database time read after
/// the locks.
/// </summary>
public sealed record SessionValidity(Guid UserId, byte[] StampHash, DateTimeOffset Now)
{
    public static SessionValidity For(LockedAccount account, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new(account.Id, SecurityStamps.Hash(account.SecurityStamp), now);
    }

    public override string ToString() => $"{nameof(SessionValidity)} {{ {UserId}, redacted }}";
}

/// <summary>A grant's exact key: the session, the action and the resource (NULL only for resource-free actions).</summary>
public sealed record GrantKey(Guid SessionId, string Action, Guid? ResourceId);

/// <summary>
/// The MFA, step-up and session data of <c>identity</c> (I04 design §5.2). Every member runs inside the caller's active
/// control-plane transaction; the account lock is taken first (the lock order users → challenge / setup / grant →
/// failure budget → authenticator → recovery codes → sessions).
/// </summary>
public interface IMfaStore
{
    /// <summary>Locks the account row (<c>FOR NO KEY UPDATE</c>) and returns it; null when it does not exist.</summary>
    Task<LockedAccount?> LockAccountAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Reads the account row without a lock (read-only paths).</summary>
    Task<LockedAccount?> FindAccountAsync(Guid userId, CancellationToken cancellationToken);

    Task<AuthenticatorState?> FindAuthenticatorAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The replay update: true when the active authenticator's last step was below <paramref name="step"/>.</summary>
    Task<bool> AdvanceStepAsync(Guid userId, long step, CancellationToken cancellationToken);

    /// <summary>Activates the authenticator (insert or re-enable a disabled one); false when one is already active.</summary>
    Task<bool> EnableAuthenticatorAsync(Guid userId, byte[] protectedSecret, long lastUsedStep, DateTimeOffset now, CancellationToken cancellationToken);

    Task DisableAuthenticatorAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The targeted update of <c>two_factor_enabled</c>, <c>security_stamp</c> and <c>concurrency_stamp</c>.</summary>
    Task SetTwoFactorAsync(Guid userId, bool enabled, string newSecurityStamp, CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredRecoveryCode>> LiveRecoveryCodesAsync(Guid userId, CancellationToken cancellationToken);

    Task<bool> UseRecoveryCodeAsync(Guid codeId, DateTimeOffset now, CancellationToken cancellationToken);

    Task RevokeRecoveryCodesAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddRecoveryCodesAsync(Guid userId, IReadOnlyList<string> hashes, CancellationToken cancellationToken);

    Task<SecondFactorBudgetState?> BudgetAsync(Guid userId, SecondFactorKind kind, CancellationToken cancellationToken);

    Task SaveBudgetAsync(Guid userId, SecondFactorKind kind, SecondFactorBudgetState state, CancellationToken cancellationToken);

    Task AddChallengeAsync(Guid id, Guid userId, byte[] bindingHash, byte[] stampHash, bool rememberMe, Guid? replacedSessionId,
        DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>The challenge's account and binding, read without a lock (to learn the account before the quotas).</summary>
    Task<(Guid UserId, byte[] BindingHash)?> PeekChallengeAsync(Guid challengeId, CancellationToken cancellationToken);

    /// <summary>Locks the challenge row (<c>FOR UPDATE</c>), after the account lock.</summary>
    Task<ChallengeState?> LockChallengeAsync(Guid challengeId, CancellationToken cancellationToken);

    Task FailChallengeAsync(Guid challengeId, CancellationToken cancellationToken);

    Task ConsumeChallengeAsync(Guid challengeId, DateTimeOffset now, CancellationToken cancellationToken);

    Task SupersedeSetupsAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddSetupAsync(Guid id, Guid userId, Guid sessionId, byte[] protectedSecret, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task<SetupState?> FindSetupAsync(Guid setupId, Guid userId, CancellationToken cancellationToken);

    Task ConsumeSetupAsync(Guid setupId, DateTimeOffset now, CancellationToken cancellationToken);

    Task SupersedeGrantsAsync(GrantKey key, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddGrantAsync(GrantKey key, Guid userId, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>A live grant exists for exactly this key and its session is valid (no consumption).</summary>
    Task<bool> HasGrantAsync(GrantKey key, SessionValidity validity, CancellationToken cancellationToken);

    /// <summary>Consumes exactly one live grant for exactly this key while its session is valid; false otherwise.</summary>
    Task<bool> ConsumeGrantAsync(GrantKey key, SessionValidity validity, CancellationToken cancellationToken);

    /// <summary>The session's absolute expiry when it is valid by §5.7; null otherwise.</summary>
    Task<DateTimeOffset?> ValidSessionExpiryAsync(Guid sessionId, SessionValidity validity, CancellationToken cancellationToken);

    /// <summary>The caller's valid sessions, newest first, after <paramref name="before"/> (exclusive), at most <paramref name="take"/>.</summary>
    Task<IReadOnlyList<SessionItem>> ValidSessionsAsync(SessionValidity validity, Guid? before, int take, CancellationToken cancellationToken);

    Task RevokeOtherSessionsAsync(Guid userId, Guid keepSessionId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Revokes one of the user's valid sessions; false when it is not one.</summary>
    Task<bool> RevokeOwnSessionAsync(Guid sessionId, SessionValidity validity, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// Protects TOTP secrets with the API Data Protection ring (A8.5; purposes <c>DocRelay.Identity.Mfa.TotpSecret.v1</c> and
/// the user id). <see cref="TryUnprotect"/> returns null when one secret cannot be unprotected (key revoked or lost).
/// </summary>
public interface IMfaSecretProtector
{
    byte[] Protect(Guid userId, byte[] secret);

    byte[]? TryUnprotect(Guid userId, byte[] protectedSecret);
}

/// <summary>Salted PBKDF2 (the framework password hasher) over <c>user id ‖ 0x00 ‖ code</c>; independent of the ring.</summary>
public interface IRecoveryCodeHasher
{
    string Hash(Guid userId, string code);

    bool Verify(Guid userId, string hash, string code);
}
