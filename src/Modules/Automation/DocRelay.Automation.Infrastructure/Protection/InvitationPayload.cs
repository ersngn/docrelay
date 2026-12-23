using DocRelay.Automation.Application.Invitations;

namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>The serialized content of an encrypted payload, with its format version. Never printed.</summary>
internal sealed record InvitationPayload(int Version, string LinkSecret, string BusinessName, DateTimeOffset DueAt, string TimeZoneId, string RecipientEmail,
    string Locale, DateTimeOffset ExpiresAt)
{
    public static InvitationPayload Of(InvitationContent content) => new(InvitationPayloadFormat.Version, content.LinkSecret, content.BusinessName, content.DueAt,
        content.TimeZoneId, content.RecipientEmail, content.Locale, content.ExpiresAt);

    public InvitationContent ToContent() => new(LinkSecret, BusinessName, DueAt, TimeZoneId, RecipientEmail, Locale, ExpiresAt);

    public override string ToString() => $"{nameof(InvitationPayload)} {{ redacted }}";
}
