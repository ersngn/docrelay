using DocRelay.Identity.Infrastructure.Configuration;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// The T01 producer of <c>identity.outbound_messages</c> (ADR-015 §8; owner decision D2). One explicit, parameterized
/// INSERT of exactly the columns <c>docrelay_control</c> may insert, in the active control-plane transaction:
/// <list type="bullet">
/// <item>no RETURNING (the role cannot SELECT <c>payload</c> and needs nothing back);</item>
/// <item><c>status = 'queued'</c>, <c>attempt_count = 0</c> and <c>user_id</c> = the transaction's <c>app.user_id</c>,
/// as the <c>outbound_self_insert</c> policy requires; any other user is rejected by the database;</item>
/// <item><c>available_at</c> is the database clock; <c>expires_at</c> is exactly the token's persisted expiry (itself
/// from the database clock), so delivery can never outlive the token (CR-I01-02);</item>
/// <item>the payload is encrypted and bound to this row (<see cref="OutboundBinding"/>); the token is never stored in
/// plaintext.</item>
/// </list>
/// </summary>
public sealed class OutboundMessageWriter(IdentityModuleDbContext db, OutboundMessageProtector protector, IOptions<EmailVerificationOptions> options)
{
    public const string EmailVerificationKind = "email_verification";

    public async Task EnqueueEmailVerificationAsync(
        Guid userId, string recipientEmail, string locale, string token, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(recipientEmail);
        ArgumentException.ThrowIfNullOrEmpty(locale);
        var id = Guid.CreateVersion7();
        var payload = protector.Protect(new OutboundBinding(id, EmailVerificationKind, recipientEmail, locale, expiresAt), new OutboundPayload(token, userId));
        var maxAttempts = options.Value.MaxDeliveryAttempts;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO identity.outbound_messages
              (id, user_id, kind, recipient_email, locale, payload, key_version, status, attempt_count, max_attempts, available_at, expires_at)
            VALUES ({id}, {userId}, {EmailVerificationKind}, {recipientEmail}, {locale}, {payload}, {OutboundMessageProtector.PayloadVersion},
                    'queued', 0, {maxAttempts}, clock_timestamp(), {expiresAt})
            """, cancellationToken).ConfigureAwait(false);
    }
}
