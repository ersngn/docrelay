namespace DocRelay.Identity.Application.Sessions;

/// <summary>The credential snapshot used for one sign-in decision (ADR-015 A8.2). Read by one reviewed statement only.</summary>
public sealed record StoredCredential(Guid AccountId, bool EmailConfirmed, string? PasswordHash, string SecurityStamp, bool TwoFactorEnabled)
{
    public override string ToString() => $"{nameof(StoredCredential)} {{ redacted }}";
}

/// <summary>A newly created business session: the handle goes to the cookie, only its hash was stored.</summary>
public sealed record CreatedSession(Guid SessionId, string Handle, DateTimeOffset ExpiresAt, bool Persistent)
{
    public override string ToString() => $"{nameof(CreatedSession)} {{ {SessionId}, redacted }}";
}

/// <summary>A session that passed validation for this request.</summary>
public sealed record ValidatedSession(Guid SessionId, Guid AccountId, DateTimeOffset ExpiresAt);

/// <summary>Reads the credential of one normalized email (the only reader of <c>password_hash</c>).</summary>
public interface ICredentialStore
{
    /// <summary>The lookup form of an email address (the same normalization as registration).</summary>
    string NormalizeEmail(string email);

    Task<StoredCredential?> FindAsync(string normalizedEmail, CancellationToken cancellationToken);
}

/// <summary>
/// Verifies a password against a stored hash through the framework hasher. Without a usable hash it verifies against a
/// synthetic one, so unknown and pending accounts cost the same password-hashing work (owner decision Q6, ADR-015 A8.4).
/// </summary>
public interface IPasswordVerifier
{
    bool Verify(string? passwordHash, string password);
}

/// <summary>
/// Durable business sessions in <c>identity.sessions</c> (ADR-015 A8.1). Every member runs inside the caller's active
/// control-plane transaction; times come from the database clock.
/// </summary>
public interface ISessionStore
{
    /// <summary>Revokes <paramref name="replacedSessionId"/> (if any) and stages a new session for the account.</summary>
    Task<CreatedSession> CreateAsync(Guid accountId, string securityStamp, bool persistent, Guid? replacedSessionId, CancellationToken cancellationToken);

    /// <summary>Revokes one session; false when it was already revoked or does not exist.</summary>
    Task<bool> RevokeAsync(Guid sessionId, DateTimeOffset? revokedAt, CancellationToken cancellationToken);

    /// <summary>
    /// I04 (design §5.9, §5.11): revokes the current session and stages its replacement with the new security stamp, the
    /// same persistence and the same absolute expiry (never extended); null when less than <paramref name="minimumRemaining"/>
    /// is left (nothing changes).
    /// </summary>
    Task<CreatedSession?> ReplaceAsync(Guid currentSessionId, Guid accountId, string securityStamp, DateTimeOffset now, TimeSpan minimumRemaining,
        CancellationToken cancellationToken);
}

/// <summary>Validates the session handle of the current request against the database (no cache).</summary>
public interface ISessionValidator
{
    Task<ValidatedSession?> ValidateAsync(string handle, CancellationToken cancellationToken);
}
