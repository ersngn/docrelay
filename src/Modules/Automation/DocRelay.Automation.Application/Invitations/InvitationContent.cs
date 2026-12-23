namespace DocRelay.Automation.Application.Invitations;

/// <summary>
/// What an invitation email says and to whom: the content that is stored encrypted until the email is sent. The address, the language and the
/// expiry are copies of the row's columns, compared after decryption. Never printed.
/// </summary>
public sealed record InvitationContent(string LinkSecret, string BusinessName, DateTimeOffset DueAt, string TimeZoneId, string RecipientEmail, string Locale,
    DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(InvitationContent)} {{ redacted }}";
}
