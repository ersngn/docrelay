using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Sessions;

/// <summary>
/// Writes <c>identity.sessions</c> inside the caller's control-plane transaction (I02, ADR-015 A8.1). Creating a session
/// revokes the one the request carried (rotation) and stages the new row; the executor flushes it before the verified
/// commit, and only then does the caller see the handle. Times come from the database clock. The handle is 256 random
/// bits; only its SHA-256 is stored.
/// </summary>
public sealed class SessionStore(IdentityModuleDbContext db, IVerificationClock clock, IOptions<SessionOptions> options) : ISessionStore
{
    public async Task<CreatedSession> CreateAsync(Guid accountId, string securityStamp, bool persistent, Guid? replacedSessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(securityStamp);
        var now = await clock.UtcNowAsync(cancellationToken).ConfigureAwait(false);
        if (replacedSessionId is { } replaced)
        {
            await db.Sessions.Where(s => s.Id == replaced && s.RevokedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, now), cancellationToken).ConfigureAwait(false);
        }

        var secret = RandomNumberGenerator.GetBytes(32);
        var session = new BusinessSession
        {
            Id = Guid.CreateVersion7(),
            UserId = accountId,
            SecretHash = SHA256.HashData(secret),
            SecurityStampHash = StampHash(securityStamp),
            Persistent = persistent,
            LastSeenAt = now,
            ExpiresAt = now + options.Value.AbsoluteLifetime,
        };
        db.Sessions.Add(session);
        return new CreatedSession(session.Id, Base64Url.EncodeToString(secret), session.ExpiresAt, persistent);
    }

    public async Task<CreatedSession?> ReplaceAsync(Guid currentSessionId, Guid accountId, string securityStamp, DateTimeOffset now, TimeSpan minimumRemaining,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(securityStamp);
        var current = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == currentSessionId && s.UserId == accountId && s.RevokedAt == null)
            .Select(s => new { s.Persistent, s.ExpiresAt }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (current is null || current.ExpiresAt - now < minimumRemaining)
        {
            return null;
        }

        // The revocation must take effect on exactly the session read above: a concurrent sign-out that committed in between
        // leaves zero rows, and then no replacement may be minted (the caller rolls back; I04 review M-1).
        if (await db.Sessions.Where(s => s.Id == currentSessionId && s.RevokedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, now), cancellationToken).ConfigureAwait(false) != 1)
        {
            return null;
        }

        var secret = RandomNumberGenerator.GetBytes(32);
        var session = new BusinessSession
        {
            Id = Guid.CreateVersion7(),
            UserId = accountId,
            SecretHash = SHA256.HashData(secret),
            SecurityStampHash = StampHash(securityStamp),
            Persistent = current.Persistent,
            LastSeenAt = now,
            ExpiresAt = current.ExpiresAt, // never extended (I04 design §5.9, D7)
        };
        db.Sessions.Add(session);
        return new CreatedSession(session.Id, Base64Url.EncodeToString(secret), session.ExpiresAt, session.Persistent);
    }

    public async Task<bool> RevokeAsync(Guid sessionId, DateTimeOffset? revokedAt, CancellationToken cancellationToken)
    {
        var at = revokedAt ?? DateTimeOffset.UtcNow; // sign-out (I02) keeps the application time; I04 passes the database time
        return await db.Sessions.Where(s => s.Id == sessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, at), cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>The stored form of a security stamp: its SHA-256.</summary>
    internal static byte[] StampHash(string securityStamp) => SHA256.HashData(Encoding.UTF8.GetBytes(securityStamp));

    /// <summary>The stored form of a handle (null when the handle is not 32 bytes of base64url).</summary>
    internal static byte[]? HandleHash(string handle)
    {
        Span<byte> secret = stackalloc byte[32];
        return Base64Url.IsValid(handle) && Base64Url.TryDecodeFromChars(handle, secret, out var written) && written == 32
            ? SHA256.HashData(secret)
            : null;
    }
}
