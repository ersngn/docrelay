namespace DocRelay.Automation.Domain.Notifications;

/// <summary>
/// The codes with a meaning for the delivery rules. A notification or attempt can carry other stable codes too (the sender's, for example
/// <c>smtp_4xx</c>), always <c>a-z0-9_</c>: never server text, an address or a name.
/// </summary>
public static class DeliveryCodes
{
    /// <summary>The provider may have accepted the message, and that cannot be known. Never sent again automatically.</summary>
    public const string OutcomeUnknown = "outcome_unknown";

    /// <summary>The payload's lifetime ended, or too little of it is left to send.</summary>
    public const string Expired = "expired";

    /// <summary>The stored payload cannot be read, or it does not belong to its row.</summary>
    public const string PayloadInvalid = "payload_invalid";

    /// <summary>The payload's key is not in the Worker's key ring.</summary>
    public const string KeyUnavailable = "key_unavailable";

    /// <summary>The provider refused this recipient: the only refusal that is a bounce.</summary>
    public const string RecipientRejected = "recipient_rejected";
}
