using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>
/// The one provider call of a send job (N01 design §4.5, §4.7): one submission, no retry, no database. Only what the sender states as definite is
/// definite; a failure it does not mark as "definitely not accepted" is unknown, so a sender that forgets the mark never causes a second email.
/// </summary>
internal sealed class InvitationEmailExecutor(IEmailSender sender) : IJobExecutor
{
    /// <summary>The sender's codes that are an answer of the server. <c>auth_failed</c> is not among them: it also covers a login that got no answer.</summary>
    private static readonly HashSet<string> Answers = new(StringComparer.Ordinal)
    {
        "service_unavailable", "sender_rejected", "smtp_4xx", "recipient_rejected", "message_rejected",
    };

    public async Task<ExternalStepResult> ExecuteAsync(ExternalStepInput input, CancellationToken cancellationToken)
    {
        var outcome = await sender.SendAsync(((InvitationEmailInput)input).Message, cancellationToken).ConfigureAwait(false);
        return ResultOf(outcome.Answer ?? outcome); // a definite answer of the server counts as what it is, not as an interruption
    }

    internal static ExternalStepResult ResultOf(SendOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var answered = Answers.Contains(outcome.Code);
        return outcome switch
        {
            { Status: EmailSendStatus.Accepted } => ExternalStepResult.Accepted,
            // A refusal of the server, or a message that cannot be sent as it is and never left this process.
            { Status: EmailSendStatus.PermanentFailure } => ExternalStepResult.Refused(outcome.Code, answered ? JobErrorCodes.ProviderRefused : JobErrorCodes.PayloadInvalid, answered),
            { DefinitelyNotAccepted: true } => ExternalStepResult.NotAccepted(outcome.Code, answered, outcome.ServerUnavailable),
            _ => ExternalStepResult.Unknown,
        };
    }
}
