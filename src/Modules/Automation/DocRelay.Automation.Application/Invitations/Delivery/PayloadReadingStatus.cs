namespace DocRelay.Automation.Application.Invitations.Delivery;

public enum PayloadReadingStatus
{
    /// <summary>Decrypted, and it belongs to its row.</summary>
    Read,

    /// <summary>The payload's key is not in the Worker's key ring, also after a second look at it.</summary>
    KeyUnavailable,

    /// <summary>Unreadable, altered, or stored for another row, address, language or expiry.</summary>
    Invalid,
}
