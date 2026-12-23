namespace DocRelay.Automation.Domain.Notifications;

/// <summary>
/// The recording rule (N01 design §4.5), used under the notification's row lock by every path that records: the send job's completion and
/// finalization, and the expiry job. It keeps INV-1: a notification whose message may have been accepted is never queued again.
/// <list type="number">
/// <item>A result of attempt N closes only the marker of N.</item>
/// <item>When the marker of another attempt is open, the effective result is unknown, whatever was passed in.</item>
/// <item>An end without a result closes an open marker as unknown. Without one it stores the reason.</item>
/// <item>A final notification is never changed; its stored reason is the effective result.</item>
/// </list>
/// </summary>
public static class RecordingRule
{
    public static RecordingDecision Decide(DeliveryState state, DeliveryRecording recording)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(recording);
        if (DeliveryStatuses.IsFinal(state.Status))
        {
            return new RecordingDecision(StoredResult(state), Status: null, Code: null, Attempt: null);
        }

        return (recording, state.OpenAttempt) switch
        {
            (DeliveryRecording.Attempted attempted, { } open) when open == attempted.AttemptNo => Record(attempted.Result, attempted.IsLastAttempt, open),
            (DeliveryRecording.Attempted attempted, null) => Record(attempted.Result, attempted.IsLastAttempt, open: null),
            (_, { } open) => Record(DeliveryResult.Unknown, isLastAttempt: true, open),
            (DeliveryRecording.Finalized finalized, null) => Record(DeliveryResult.NotAccepted(state.LastErrorCode ?? finalized.JobCode), isLastAttempt: true, open: null),
            _ => Record(DeliveryResult.NotAccepted(DeliveryCodes.Expired), isLastAttempt: true, open: null),
        };
    }

    /// <summary>The effective result of a notification that is already final.</summary>
    public static DeliveryResult StoredResult(DeliveryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!DeliveryStatuses.IsFinal(state.Status))
        {
            throw new ArgumentException("The notification is not final.", nameof(state));
        }

        return state switch
        {
            { Status: DeliveryStatus.Sent or DeliveryStatus.Delivered } => DeliveryResult.Accepted,
            { LastErrorCode: DeliveryCodes.OutcomeUnknown } => DeliveryResult.Unknown,
            _ => DeliveryResult.Refused(state.LastErrorCode ?? DeliveryStatuses.ToWire(state.Status)),
        };
    }

    private static RecordingDecision Record(DeliveryResult result, bool isLastAttempt, int? open)
    {
        var (attempt, notification) = result switch
        {
            { Kind: DeliveryResultKind.Accepted } => (DeliveryStatus.Sent, DeliveryStatus.Sent),
            { Kind: DeliveryResultKind.Refused, Code: DeliveryCodes.RecipientRejected } => (DeliveryStatus.Bounced, DeliveryStatus.Bounced),
            { Kind: DeliveryResultKind.NotAccepted } when !isLastAttempt => (DeliveryStatus.Failed, DeliveryStatus.Queued),
            _ => (DeliveryStatus.Failed, DeliveryStatus.Failed),
        };
        return new RecordingDecision(result, notification, result.Code, open is { } number ? new ClosedAttempt(number, attempt, result.Code) : null);
    }
}
