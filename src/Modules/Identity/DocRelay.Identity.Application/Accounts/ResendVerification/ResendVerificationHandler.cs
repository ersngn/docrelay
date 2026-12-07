using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Accounts.ResendVerification;

/// <summary>
/// ResendVerification (unchanged contract): readiness first, then the shared reissue, which replaces the single token
/// within the cooldown and the persistent issuance cap (ADR-015 Amendment A3). Always the same acknowledgement.
/// </summary>
public sealed class ResendVerificationHandler(IVerificationReadiness readiness, VerificationReissue reissue, DocRelay.Identity.Application.Accounts.Consent.IConsentRecorder consentRecorder)
    : ICommandHandler<ResendVerificationCommand, Acknowledgement>
{
    public async Task<Result<Acknowledgement>> HandleAsync(ResendVerificationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (ConsentMutation.Is("second-consent-writer"))
        {
            consentRecorder.Record(new DocRelay.Identity.Application.Accounts.Consent.ActivationConsent(Guid.Empty, "en", "x", null));
        }

        if (!readiness.CanIssueVerification)
        {
            return AccountErrors.Unavailable;
        }

        var found = await reissue.FindAsync(command.Email!, cancellationToken).ConfigureAwait(false);
        return await reissue.ReissueAsync(found, command.Locale, ReissueTrigger.Resend, cancellationToken).ConfigureAwait(false);
    }
}
