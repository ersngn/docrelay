using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Configuration;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Tokens;

/// <summary>
/// The persisted state of the one active email-verification token of an account (owner decision D6), stored in the
/// canonical <c>identity.user_tokens</c> row <c>(user_id, 'DocRelay', 'EmailVerification')</c>. It never holds the raw
/// token: only a versioned HMAC-SHA256 digest over the purpose, user, key version, issue time, expiry and the secret,
/// so issue time and expiry cannot be altered without invalidating the digest. The active/consumed flag is not covered
/// by the digest (a compromised control credential could flip it back); replay is still harmless because the account
/// is confirmed by then and <c>users_activation_guard</c> rejects any further activation.
/// The same row also carries the account's recent issuance times (CR-I01-06): the persistent, per-account issuance cap
/// needs no new table, column or privilege. They are abuse-control bookkeeping, not a security boundary, so they are
/// not covered by the digest.
/// Wire format of <c>value</c>:
/// <c>v2.{keyVersion}.{issuedUnixMs}.{expiresUnixMs}.{a|c}.{digest base64url}.{issuedUnixMs-…}</c>, the last field
/// listing the issuances inside the window (oldest first, the current one last, at most the configured limit).
/// </summary>
internal sealed record VerificationTokenState(int KeyVersion, long IssuedAtMs, long ExpiresAtMs, bool Consumed, string Digest, IReadOnlyList<long> Issuances)
{
    public string Format() => string.Create(CultureInfo.InvariantCulture,
        $"v2.{KeyVersion}.{IssuedAtMs}.{ExpiresAtMs}.{(Consumed ? 'c' : 'a')}.{Digest}.{string.Join('-', Issuances)}");

    public static VerificationTokenState? Parse(string? value)
    {
        var parts = value?.Split('.');
        if (parts is not ["v2", var kv, var issued, var expires, var state, var digest, var history]
            || !int.TryParse(kv, NumberStyles.None, CultureInfo.InvariantCulture, out var keyVersion)
            || !long.TryParse(issued, NumberStyles.None, CultureInfo.InvariantCulture, out var issuedAt)
            || !long.TryParse(expires, NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt)
            || state is not ("a" or "c") || digest.Length == 0)
        {
            return null;
        }

        var issuances = new List<long>();
        foreach (var item in history.Split('-'))
        {
            if (!long.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var at))
            {
                return null;
            }

            issuances.Add(at);
        }

        return new VerificationTokenState(keyVersion, issuedAt, expiresAt, state == "c", digest, issuances);
    }

    /// <summary>Whether the token can still be consumed at <paramref name="nowMs"/> (active and unexpired).</summary>
    public bool IsValidAt(long nowMs) => !Consumed && nowMs < ExpiresAtMs;

    public override string ToString() => $"{nameof(VerificationTokenState)} {{ redacted }}";
}

/// <summary>
/// The locked token row of an account: <see cref="State"/> is null when the stored value cannot be read (for example a
/// pre-v2 value). An unreadable row allows no issuance (fail closed): it is never treated as "no history".
/// </summary>
internal sealed record StoredVerificationToken(VerificationTokenState? State)
{
    public override string ToString() => $"{nameof(StoredVerificationToken)} {{ redacted }}";
}

/// <summary>The issuance policy refused an issuance at its re-check under the lock (for example after a clock step).</summary>
internal sealed class VerificationIssuanceDeniedException() : InvalidOperationException("The verification issuance policy does not allow a new token now.");

/// <summary>
/// Issues and consumes single-use email-verification tokens inside the active control-plane transaction.
/// <list type="bullet">
/// <item><b>Token:</b> base64url(user id, 16 bytes ‖ 32 cryptographically random bytes) = 64 characters, inside the
/// committed 16–512 bound. The user id is not secret; the random part provides the strength.</item>
/// <item><b>One active token per account and purpose:</b> issuing replaces the row's state, so any previous token stops
/// validating (owner decision D5).</item>
/// <item><b>Issuance policy (CR-I01-06):</b> a new issuance needs the cooldown since the last one to have passed and
/// fewer than the configured number of issuances inside the rolling window; <see cref="IssueAsync"/> enforces it under
/// the row lock for every issuer, so no path, concurrent request or application instance can bypass it.</item>
/// <item><b>Time:</b> issue, expiry and consumption use <see cref="IVerificationClock"/> (the database clock, read after
/// the row locks); the queued message's expiry is this token's exact expiry (CR-I01-02).</item>
/// <item><b>Consumption:</b> the row is locked, the digest compared in constant time, expiry checked against the
/// database clock read after the lock, then a conditional UPDATE from exactly the read state to the consumed state; it affects one row
/// at most once, so exactly one concurrent confirmation can succeed. The caller commits it with the email
/// confirmation, in one transaction.</item>
/// </list>
/// Neither the raw token, the digest nor key material is ever logged.
/// </summary>
public sealed class EmailVerificationTokens(
    IdentityModuleDbContext db, VerificationTokenKeys keys, IVerificationClock clock, IOptions<EmailVerificationOptions> options)
{
    // Exact expiry of each token issued in this scope, for the outbound message (the Identity provider API returns only
    // the token string; this is the smallest internal contract that carries the persisted expiry to the producer).
    private readonly Dictionary<string, DateTimeOffset> _issued = new(StringComparer.Ordinal);

    public const string LoginProvider = "DocRelay";
    public const string TokenName = "EmailVerification";
    public const int TokenLength = 64;

    private const int SecretBytes = 32;
    private static readonly byte[] DomainLabel = Encoding.UTF8.GetBytes("docrelay:email-verification:v1");

    /// <summary>The user a token refers to, if the token is well formed (it does not prove anything by itself).</summary>
    public static bool TryReadUserId(string? token, out Guid userId)
    {
        userId = Guid.Empty;
        if (!TryDecode(token, out var raw))
        {
            return false;
        }

        userId = new Guid(raw.AsSpan(0, 16), bigEndian: true);
        return userId != Guid.Empty;
    }

    /// <summary>The current token row, if any (validity, cooldown, issuance window); locks the row.</summary>
    internal async Task<StoredVerificationToken?> ReadForUpdateAsync(Guid userId, CancellationToken cancellationToken)
    {
        var values = await db.Database.SqlQuery<string?>($"""
            SELECT value AS "Value" FROM identity.user_tokens
            WHERE user_id = {userId} AND login_provider = {LoginProvider} AND name = {TokenName}
            FOR UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return values.Count == 0 ? null : new StoredVerificationToken(VerificationTokenState.Parse(values[0]));
    }

    /// <summary>The current database time (after the caller's row locks), for the resend cooldown.</summary>
    public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) => clock.UtcNowAsync(cancellationToken);

    /// <summary>
    /// Whether a new token may be issued at <paramref name="now"/> after <paramref name="previous"/>: the cooldown since
    /// the last issuance has passed and the rolling window holds fewer than the limit (issuances strictly newer than
    /// <c>now − window</c> count). No row: the first issuance. An unreadable row: never (fail closed).
    /// </summary>
    internal bool MayIssue(StoredVerificationToken? stored, DateTimeOffset now) =>
        stored is null
        || (stored.State is { } previous
            && now.ToUnixTimeMilliseconds() - previous.IssuedAtMs >= (long)options.Value.ResendCooldown.TotalMilliseconds
            && InWindow(previous, now.ToUnixTimeMilliseconds()).Count < options.Value.IssuanceLimit);

    private List<long> InWindow(VerificationTokenState? previous, long nowMs)
    {
        var windowStart = nowMs - (long)options.Value.IssuanceWindow.TotalMilliseconds;
        return previous is null ? [] : previous.Issuances.Where(at => at > windowStart).ToList();
    }

    /// <summary>The persisted expiry of a token issued in this scope.</summary>
    public DateTimeOffset ExpiryOf(string token) =>
        _issued.TryGetValue(token, out var expiresAt) ? expiresAt : throw new InvalidOperationException("The token was not issued in this scope.");

    /// <summary>
    /// Creates a new token for the account, replacing (and so invalidating) any previous one, and records the issuance.
    /// It locks the token row and refuses (an invariant violation, never reached through the handlers, which check
    /// <see cref="MayIssue"/> first under the same locks) an issuance the policy does not allow.
    /// </summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> IssueAsync(Guid userId, string purpose, CancellationToken cancellationToken)
    {
        var previous = await ReadForUpdateAsync(userId, cancellationToken).ConfigureAwait(false);
        var issuedAt = await clock.UtcNowAsync(cancellationToken).ConfigureAwait(false);
        if (!MayIssue(previous, issuedAt))
        {
            throw new VerificationIssuanceDeniedException();
        }

        var issuances = InWindow(previous?.State, issuedAt.ToUnixTimeMilliseconds());
        issuances.Add(issuedAt.ToUnixTimeMilliseconds());
        var raw = new byte[16 + SecretBytes];
        userId.TryWriteBytes(raw.AsSpan(0, 16), bigEndian: true, out _);
        RandomNumberGenerator.Fill(raw.AsSpan(16));
        // Whole milliseconds everywhere (state, outbound expires_at, payload binding), whatever the configured lifetime.
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds((issuedAt + options.Value.TokenLifetime).ToUnixTimeMilliseconds());
        var keyVersion = keys.ActiveVersion;
        var state = new VerificationTokenState(keyVersion, issuedAt.ToUnixTimeMilliseconds(), expiresAt.ToUnixTimeMilliseconds(), false,
            Digest(keys.Active, purpose, userId, keyVersion, issuedAt.ToUnixTimeMilliseconds(), expiresAt.ToUnixTimeMilliseconds(), raw.AsSpan(16)),
            issuances);
        var value = state.Format();

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO identity.user_tokens (user_id, login_provider, name, value)
            VALUES ({userId}, {LoginProvider}, {TokenName}, {value})
            ON CONFLICT (user_id, login_provider, name) DO UPDATE SET value = EXCLUDED.value
            """, cancellationToken).ConfigureAwait(false);

        var token = Base64Url.EncodeToString(raw);
        CryptographicOperations.ZeroMemory(raw);
        _issued[token] = expiresAt;
        return (token, expiresAt);
    }

    /// <summary>Validates and consumes the token for <paramref name="userId"/>; false for every kind of invalid token.</summary>
    public async Task<bool> ConsumeAsync(string? token, Guid userId, string purpose, CancellationToken cancellationToken)
    {
        if (!TryDecode(token, out var raw) || new Guid(raw.AsSpan(0, 16), bigEndian: true) != userId)
        {
            return false;
        }

        try
        {
            var values = await db.Database.SqlQuery<string?>($"""
                SELECT value AS "Value" FROM identity.user_tokens
                WHERE user_id = {userId} AND login_provider = {LoginProvider} AND name = {TokenName}
                FOR UPDATE
                """).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (values is not [var current] || VerificationTokenState.Parse(current) is not { Consumed: false } state
                || (await clock.UtcNowAsync(cancellationToken).ConfigureAwait(false)).ToUnixTimeMilliseconds() >= state.ExpiresAtMs
                || !keys.TryGet(state.KeyVersion, out var key))
            {
                return false;
            }

            var expected = Digest(key, purpose, userId, state.KeyVersion, state.IssuedAtMs, state.ExpiresAtMs, raw.AsSpan(16));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(state.Digest)))
            {
                return false;
            }

            var consumed = (state with { Consumed = true }).Format();
            var updated = await db.Database.ExecuteSqlAsync($"""
                UPDATE identity.user_tokens SET value = {consumed}
                WHERE user_id = {userId} AND login_provider = {LoginProvider} AND name = {TokenName} AND value = {current}
                """, cancellationToken).ConfigureAwait(false);
            return updated == 1;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static bool TryDecode(string? token, out byte[] raw)
    {
        raw = [];
        if (token is not { Length: TokenLength })
        {
            return false;
        }

        var buffer = new byte[16 + SecretBytes];
        if (!Base64Url.IsValid(token, out var decodedLength) || decodedLength != buffer.Length
            || Base64Url.DecodeFromChars(token, buffer) != buffer.Length)
        {
            return false;
        }

        raw = buffer;
        return true;
    }

    private static string Digest(byte[] key, string purpose, Guid userId, int keyVersion, long issuedAtMs, long expiresAtMs, ReadOnlySpan<byte> secret)
    {
        var purposeBytes = Encoding.UTF8.GetBytes(purpose);
        var input = new byte[DomainLabel.Length + 1 + purposeBytes.Length + 1 + 16 + 4 + 8 + 8 + secret.Length];
        var span = input.AsSpan();
        DomainLabel.CopyTo(span);
        span = span[(DomainLabel.Length + 1)..];
        purposeBytes.CopyTo(span);
        span = span[(purposeBytes.Length + 1)..];
        userId.TryWriteBytes(span, bigEndian: true, out _);
        span = span[16..];
        BinaryPrimitives.WriteInt32BigEndian(span, keyVersion);
        BinaryPrimitives.WriteInt64BigEndian(span[4..], issuedAtMs);
        BinaryPrimitives.WriteInt64BigEndian(span[12..], expiresAtMs);
        secret.CopyTo(span[20..]);
        var mac = HMACSHA256.HashData(key, input);
        CryptographicOperations.ZeroMemory(input);
        return Base64Url.EncodeToString(mac);
    }
}

/// <summary>
/// The ASP.NET Core Identity token-provider integration (owner decision D6): <c>UserManager</c>'s email-confirmation
/// APIs use this provider, which persists through <see cref="EmailVerificationTokens"/>. Only the email-confirmation
/// purpose is accepted (purpose separation); it is never a two-factor provider.
/// </summary>
public sealed class EmailVerificationTokenProvider(EmailVerificationTokens tokens) : IUserTwoFactorTokenProvider<DocRelayUser>
{
    public const string ProviderName = "DocRelayEmailVerification";

    public static string Purpose => UserManager<DocRelayUser>.ConfirmEmailTokenPurpose;

    public async Task<string> GenerateAsync(string purpose, UserManager<DocRelayUser> manager, DocRelayUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!string.Equals(purpose, Purpose, StringComparison.Ordinal))
        {
            throw new NotSupportedException("This provider only issues email-verification tokens.");
        }

        return (await tokens.IssueAsync(user.Id, purpose, CancellationToken.None).ConfigureAwait(false)).Token;
    }

    public Task<bool> ValidateAsync(string purpose, string token, UserManager<DocRelayUser> manager, DocRelayUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return string.Equals(purpose, Purpose, StringComparison.Ordinal)
            ? tokens.ConsumeAsync(token, user.Id, purpose, CancellationToken.None)
            : Task.FromResult(false);
    }

    public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<DocRelayUser> manager, DocRelayUser user) => Task.FromResult(false);
}
