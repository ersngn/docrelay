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
    /// <summary>
    /// Only for a <see cref="EmailSendStatus.TransientFailure"/> (ADR-015 Amendment A13): the server <b>cannot</b> have accepted the message, so another
    /// attempt is no duplicate. False by default: a sender that does not know, or forgets to say, reports an uncertain submission. A caller that must
    /// never send twice repeats only what is marked; Identity's relay does not look at it.
    /// </summary>
    public bool DefinitelyNotAccepted { get; private init; }

    /// <summary>
    /// The server's definite answer when this outcome only says that the submission was interrupted (N01): a login that the server demands at some command, or a refused DATA. A caller that
    /// treats a definite answer differently uses it instead of the outcome. Identity's relay does not look at it, so its approved behaviour stays as it is.
    /// </summary>
    public SendOutcome? Answer { get; private init; }

    public static SendOutcome Accepted { get; } = new(EmailSendStatus.Accepted, "accepted", ServerUnavailable: false);

    public static SendOutcome Transient(string code, bool serverUnavailable = false, bool definitelyNotAccepted = false) =>
        new(EmailSendStatus.TransientFailure, code, serverUnavailable) { DefinitelyNotAccepted = definitelyNotAccepted };

    /// <summary>An interruption that the server caused with a definite answer.</summary>
    public static SendOutcome Interrupted(SendOutcome answer) =>
        new(EmailSendStatus.TransientFailure, "submission_interrupted", ServerUnavailable: false) { DefinitelyNotAccepted = true, Answer = answer };

    public static SendOutcome Permanent(string code) => new(EmailSendStatus.PermanentFailure, code, ServerUnavailable: false);
}
