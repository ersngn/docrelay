namespace DocRelay.BuildingBlocks.Infrastructure.Email;

/// <summary>
/// The email transport port (ADR-015 §8, owned by I01-T04, reused by N01). One message in, one classified outcome out.
/// An implementation never retries by itself, never throws for a transport failure and never reports
/// <see cref="EmailSendStatus.Accepted"/> unless a server accepted the message. Every implementation must pass the
/// <c>EmailSenderContractTests</c> (convention).
/// </summary>
public interface IEmailSender
{
    /// <summary>Whether this sender can submit at all; a caller claims no work while it is false.</summary>
    bool IsConfigured { get; }

    Task<SendOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}
