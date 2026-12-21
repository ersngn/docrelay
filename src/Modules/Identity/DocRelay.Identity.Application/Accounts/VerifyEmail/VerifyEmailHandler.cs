using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Accounts.Consent;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Accounts;

namespace DocRelay.Identity.Application.Accounts.VerifyEmail;

/// <summary>
/// VerifyEmail = activation (ADR-015 Amendment A2). In one control-plane transaction: lock the account, lock and read its
/// token, read the database clock, check the token (active, unexpired, known key, digest), consume it, apply the
/// framework password policy and hash, then activate (password, display name, confirmation, new stamps) in one
/// statement that <c>users_activation_guard</c> accepts only as the pending → confirmed transition, and stage the consent
/// records of this activation (Amendment A5), which the executor writes before the commit. Anything else rolls back, so
/// the token stays usable. No session, workspace or sign-in.
/// <para>The consent checks come first and use one snapshot of the published versions: they depend only on the request
/// and the configuration, never on the token or the account, so their answers reveal nothing about either.</para>
/// </summary>
public sealed class VerifyEmailHandler(
    IVerificationReadiness readiness,
    IVerificationTokenService tokenService,
    IAccountStore accounts,
    IVerificationTokenStore tokens,
    IVerificationClock clock,
    IPasswordCredentials passwords,
    IConsentPolicy consentPolicy,
    IConsentRecorder consentRecorder,
    IConsentDriftLog consentDrift,
    AccountAdmission admission,
    IControlPlaneTransaction transaction) : ICommandHandler<VerifyEmailCommand, Acknowledgement>
{
    private static readonly Result<Acknowledgement> Invalid = AccountErrors.InvalidToken;

    public async Task<Result<Acknowledgement>> HandleAsync(VerifyEmailCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var published = consentPolicy.Current;
        if (!readiness.CanVerify || published.Terms is not { } termsVersion)
        {
            return AccountErrors.Unavailable; // activation is closed until a terms version is published
        }

        if (command.AcceptTerms != true)
        {
            return AccountErrors.TermsNotAccepted;
        }

        if (!string.Equals(command.TermsVersion, termsVersion, StringComparison.Ordinal))
        {
            consentDrift.RefusedVersion(ConsentRules.TermsDocument);
            return AccountErrors.StaleTermsVersion;
        }

        string? marketingVersion = null;
        if (command.MarketingConsent == true)
        {
            if (published.Marketing is null)
            {
                consentDrift.RefusedVersion(ConsentRules.MarketingDocument);
                return AccountErrors.MarketingConsentClosed;
            }

            if (!string.Equals(command.MarketingConsentVersion, published.Marketing, StringComparison.Ordinal))
            {
                consentDrift.RefusedVersion(ConsentRules.MarketingDocument);
                return AccountErrors.StaleMarketingVersion;
            }

            marketingVersion = published.Marketing;
        }

        if (!tokenService.TryReadAccountId(command.Token, out var accountId))
        {
            return Invalid;
        }

        // I04-SEC-01 §12 V-1: the anonymous Verification bucket, keyed by the token's account id before any database access. A
        // refusal depends only on the requests in flight for that id, never on the account's existence or state.
        using var lease = admission.TryEnter(AdmissionOperation.VerifyEmail, accountId);
        if (lease is null)
        {
            return AccountAdmission.Refused;
        }

        // No control-plane user: activation writes no outbound row, and the token's account id is only a lookup key.
        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            // A confirmed account is never locked from here (confirmation is monotonic): the same invalid-token answer.
            if (await accounts.IsConfirmedAsync(accountId, ct).ConfigureAwait(false))
            {
                return TransactionOutcome.Rollback(Invalid);
            }

            var account = await accounts.ReadForUpdateAsync(accountId, ct).ConfigureAwait(false);
            if (account is not { IsPending: true })
            {
                return TransactionOutcome.Rollback(Invalid);
            }

            var stored = await tokens.ReadForUpdateAsync(accountId, ct).ConfigureAwait(false);
            var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
            if (stored.State is not { } state || !state.IsValidAt(now) || !tokenService.Verify(command.Token!, accountId, state))
            {
                return TransactionOutcome.Rollback(Invalid);
            }

            // The store re-checks the consumption under the locks with its own clock reading (expiry, same token).
            if (!await tokens.SaveAsync(accountId, stored, state.Consume(), ct).ConfigureAwait(false))
            {
                return TransactionOutcome.Rollback(Invalid);
            }

            var hash = await passwords.HashAsync(account, command.Password!, ct).ConfigureAwait(false);
            if (!hash.IsSuccess)
            {
                // A rejection without any framework reason keeps the answer it had before A4: the safe token error.
                return TransactionOutcome.Rollback(hash.Error.FieldErrors.Count == 0 ? Invalid : Result<Acknowledgement>.Failure(hash.Error));
            }

            var activated = await accounts.ActivateAsync(
                new AccountActivation(accountId, hash.Value, command.DisplayName!, account.ConcurrencyStamp), ct).ConfigureAwait(false);
            if (!activated)
            {
                return TransactionOutcome.Rollback(Invalid);
            }

            // The versions compared above are the ones recorded; the configuration is not read again.
            consentRecorder.Record(new ActivationConsent(accountId, command.Locale!, termsVersion, marketingVersion));
            return TransactionOutcome.Commit(Result<Acknowledgement>.Success(Acknowledgement.Instance));
        }, cancellationToken).ConfigureAwait(false);
    }
}
