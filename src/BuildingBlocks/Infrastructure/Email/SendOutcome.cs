namespace DocRelay.BuildingBlocks.Infrastructure.Email;

/// <summary>How a submission ended (ADR-015 §8).</summary>
public enum EmailSendStatus
{
    /// <summary>The server answered the final 250 after DATA. Not delivery to the mailbox, not reading.</summary>
    Accepted,

    /// <summary>The message was not accepted, or the outcome is unknown; a later attempt may succeed.</summary>
    TransientFailure,

    /// <summary>The server refused the message or the message cannot be sent as it is; another attempt will not help.</summary>
    PermanentFailure,
}

/// <summary>
/// A classified submission result with a stable operational <see cref="Code"/> (never server text or a recipient).
/// <see cref="ServerUnavailable"/> marks a failure that every message would hit right now (connection, TLS,
/// authentication, sender rejected); a caller stops and pauses on it. It says nothing about attempts.
/// </summary>
public sealed record SendOutcome(EmailSendStatus Status, string Code, bool ServerUnavailable)
{
    public static SendOutcome Accepted { get; } = new(EmailSendStatus.Accepted, "accepted", ServerUnavailable: false);

    public static SendOutcome Transient(string code, bool serverUnavailable = false) => new(EmailSendStatus.TransientFailure, code, serverUnavailable);

    public static SendOutcome Permanent(string code) => new(EmailSendStatus.PermanentFailure, code, ServerUnavailable: false);
}
