namespace DocRelay.BuildingBlocks.Infrastructure.Email;

/// <summary>
/// One email to submit (ADR-015 §8, Amendment A7): the recipient, a subject and the same content as plain text and HTML.
/// The sender identity comes from the transport's configuration, never from the caller. <see cref="CorrelationId"/> is
/// the caller's stable id for this message (for Identity: the outbound row id); the transport derives the Message-ID from
/// it, so every attempt of one message carries the same Message-ID.
/// </summary>
public sealed record EmailMessage(string To, string Subject, string TextBody, string HtmlBody, Guid CorrelationId)
{
    public override string ToString() => $"{nameof(EmailMessage)} {{ redacted }}";
}
