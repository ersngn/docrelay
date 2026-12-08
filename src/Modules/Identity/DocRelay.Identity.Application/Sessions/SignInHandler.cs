using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Accounts;

namespace DocRelay.Identity.Application.Sessions;

/// <summary>
/// Sign in (I02, ADR-015 A8; design note I02 §4.2). After the per-client limit and quota of the HTTP edge:
/// <list type="number">
/// <item>readiness (the quota partition key needs the verification-token key) — otherwise 503, no lookup;</item>
/// <item>the two account quotas (per account and client address, then per account), consumed for every attempt whether or
/// not the email belongs to an account, so a 429 discloses nothing;</item>
/// <item>the credential of the normalized email (one reviewed statement, rollback-only);</item>
/// <item>one password verification on every path (a synthetic hash when there is none, owner decision Q6);</item>
/// <item>the decision (<see cref="SignInPolicy"/>); every refusal is the same outcome;</item>
/// <item>on success one committed transaction revokes the session the request carried (rotation) and stages the new one.
/// Its failure or an ambiguous commit propagates (500); the handle is returned only after the confirmed commit.</item>
/// </list>
/// </summary>
public sealed class SignInHandler(
    IVerificationReadiness readiness,
    RequestQuota quota,
    ICredentialStore credentials,
    IPasswordVerifier passwords,
    ISessionStore sessions,
    IControlPlaneTransaction transaction) : ICommandHandler<SignInCommand, SignInOutcome>
{
    /// <summary>Separates the email from the client partition in the combined account-and-client partition.</summary>
    public const char PartitionSeparator = '\u0001';

    public async Task<Result<SignInOutcome>> HandleAsync(SignInCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!readiness.CanVerify)
        {
            return SignInOutcome.Unavailable;
        }

        var email = credentials.NormalizeEmail(command.Email!);
        foreach (var (operation, partition, limit) in new[]
                 {
                     (RequestQuotaOperation.SignInAccountClient, email + PartitionSeparator + command.ClientPartition, command.AccountClientQuota),
                     (RequestQuotaOperation.SignInAccount, email, command.AccountQuota),
                 })
        {
            var decision = await quota.ConsumeAsync(operation, partition, limit.PermitLimit, limit.Window, cancellationToken).ConfigureAwait(false);
            if (decision.Outcome == QuotaOutcome.Limited)
            {
                return SignInOutcome.Limited(decision.RetryAfter);
            }

            if (decision.Outcome != QuotaOutcome.Allowed)
            {
                return SignInOutcome.Unavailable;
            }
        }

        var credential = (await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
            TransactionOutcome.Rollback(await credentials.FindAsync(email, ct).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false));

        // A pending account has no password; only a confirmed account's hash is ever verified for real.
        var usableHash = credential is { EmailConfirmed: true } ? credential.PasswordHash : null;
        var verified = passwords.Verify(usableHash, command.Password!);
        if (!SignInPolicy.MaySignIn(credential is not null, credential?.EmailConfirmed == true, verified, credential?.TwoFactorEnabled == true))
        {
            return SignInOutcome.Refused(secondFactor: verified && credential?.TwoFactorEnabled == true);
        }

        var created = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Commit(await sessions.CreateAsync(
                credential!.AccountId, credential.SecurityStamp, command.RememberMe, command.PresentedSessionId, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return SignInOutcome.SignedIn(created);
    }
}
