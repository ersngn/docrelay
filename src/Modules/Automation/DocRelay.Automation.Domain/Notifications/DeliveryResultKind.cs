namespace DocRelay.Automation.Domain.Notifications;

/// <summary>What is known about one attempt to hand a message to the provider.</summary>
public enum DeliveryResultKind
{
    /// <summary>The provider may have accepted it.</summary>
    Unknown,

    Accepted,

    /// <summary>Definitely not accepted; a later attempt may succeed.</summary>
    NotAccepted,

    /// <summary>Definite and final.</summary>
    Refused,
}
