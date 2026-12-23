namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>Decrypts a stored invitation and compares it with its row. The Worker's side only; it never creates a key.</summary>
public interface IInvitationPayloadReader
{
    PayloadReading Read(StoredInvitation invitation);
}
