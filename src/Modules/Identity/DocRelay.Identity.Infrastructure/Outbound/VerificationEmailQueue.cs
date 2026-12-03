using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Verification;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// The T01 producer of <c>identity.outbound_messages</c> (ADR-015 §8; owner decision D2). It stages one row through EF
/// Core; the control-plane transaction flushes it with the token state, atomically. The INSERT lists exactly the
/// columns <c>docrelay_control</c> may insert and returns nothing (the role cannot read the payload). The row satisfies
/// <c>outbound_self_insert</c> (queued, no attempts, <c>user_id</c> = the transaction's account); its payload is
/// encrypted and bound to this row, and it expires exactly with the token.
/// </summary>
public sealed class VerificationEmailQueue(IdentityModuleDbContext db, OutboundMessageProtector protector, IOptions<EmailVerificationOptions> options)
    : IVerificationEmailQueue
{
    public void Enqueue(VerificationEmail email)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentException.ThrowIfNullOrEmpty(email.Recipient);
        ArgumentException.ThrowIfNullOrEmpty(email.Locale);
        // Both times are always written explicitly (no database default applies): an unset value is a caller error.
        ArgumentOutOfRangeException.ThrowIfEqual(email.AvailableAt, default);
        ArgumentOutOfRangeException.ThrowIfEqual(email.ExpiresAt, default);
        var id = Guid.CreateVersion7();
        var binding = new OutboundBinding(id, OutboundMessageKinds.EmailVerification, email.Recipient, email.Locale, email.ExpiresAt);
        db.OutboundMessages.Add(new OutboundMessage
        {
            Id = id,
            UserId = email.AccountId,
            Kind = OutboundMessageKinds.EmailVerification,
            RecipientEmail = email.Recipient,
            Locale = email.Locale,
            Payload = protector.Protect(binding, new OutboundPayload(email.Token, email.AccountId)),
            KeyVersion = OutboundMessageProtector.PayloadVersion,
            Status = OutboundMessageStatuses.Queued,
            AttemptCount = 0,
            MaxAttempts = options.Value.MaxDeliveryAttempts,
            AvailableAt = email.AvailableAt,
            ExpiresAt = email.ExpiresAt,
        });
    }
}
