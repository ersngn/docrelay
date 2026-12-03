using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Verification;

/// <summary>
/// The verification issuance step shared by Register and ResendVerification, inside the caller's control-plane
/// transaction and after the caller locked the account row. It locks and reads the token row, reads the database clock
/// once, applies <see cref="VerificationIssuancePolicy"/> once, and only for <see cref="IssuanceDecision.Issue"/> writes
/// the new token state and stages its encrypted message (flushed by the transaction before commit). The caller commits
/// only on Issue.
/// </summary>
public sealed class VerificationIssuer(
    IVerificationTokenStore tokens,
    IVerificationClock clock,
    IVerificationTokenService tokenService,
    IVerificationEmailQueue emails,
    IssuanceSettings settings)
{
    /// <param name="target">The locked account id (a fresh id matching no row when the account is unknown or confirmed,
    /// so every state runs the same statements).</param>
    /// <param name="account">The locked account, if it exists.</param>
    /// <param name="requestedLocale">The request's locale; the account's locale when absent or unsupported.</param>
    public async Task<IssuanceDecision> IssueIfAllowedAsync(
        Guid target, AccountSnapshot? account, string? requestedLocale, ReissueTrigger trigger, CancellationToken cancellationToken)
    {
        var stored = await tokens.ReadForUpdateAsync(target, cancellationToken).ConfigureAwait(false);
        var now = await clock.UtcNowAsync(cancellationToken).ConfigureAwait(false);
        var decision = VerificationIssuancePolicy.Decide(account is { IsPending: true }, stored, now, trigger, settings);
        if (decision != IssuanceDecision.Issue)
        {
            return decision;
        }

        var issued = tokenService.Issue(account!.Id, VerificationIssuancePolicy.Plan(stored, now, settings));
        await tokens.SaveAsync(account.Id, stored, issued.State, cancellationToken).ConfigureAwait(false);
        var locale = AccountRules.IsSupportedLocale(requestedLocale) ? requestedLocale! : account.Locale;
        emails.Enqueue(new VerificationEmail(account.Id, account.Email, locale, issued.Token, issued.ExpiresAt, now));
        return decision;
    }
}
