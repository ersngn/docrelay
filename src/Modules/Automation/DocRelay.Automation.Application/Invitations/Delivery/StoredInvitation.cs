namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>A stored invitation as the Worker reads it: the row's own values and the encrypted payload. Never printed.</summary>
public sealed record StoredInvitation(NotificationBinding Binding, string RecipientEmail, string Locale, DateTimeOffset ExpiresAt, byte[] ProtectedPayload)
{
    public override string ToString() => $"{nameof(StoredInvitation)} {{ redacted }}";
}
