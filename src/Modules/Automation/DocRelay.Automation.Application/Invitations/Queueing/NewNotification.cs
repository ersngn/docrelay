namespace DocRelay.Automation.Application.Invitations.Queueing;

/// <summary>A notification to queue, with its encrypted payload. Never printed.</summary>
public sealed record NewNotification(Guid Id, Guid WorkspaceId, Guid CollectionId, string Kind, string RecipientEmail, string Locale, string BusinessKey,
    byte[] ProtectedPayload, DateTimeOffset PayloadExpiresAt)
{
    public override string ToString() => $"{nameof(NewNotification)} {{ redacted }}";
}
