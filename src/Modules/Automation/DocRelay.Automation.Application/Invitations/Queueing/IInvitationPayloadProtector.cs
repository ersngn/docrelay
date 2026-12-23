namespace DocRelay.Automation.Application.Invitations.Queueing;

/// <summary>Encrypts the content of an invitation for exactly one notification row. The API host's side only; the Worker has a reader of its own.</summary>
public interface IInvitationPayloadProtector
{
    /// <summary>The encrypted payload, or null while the key ring is not usable.</summary>
    byte[]? TryProtect(NotificationBinding binding, InvitationContent content);
}
