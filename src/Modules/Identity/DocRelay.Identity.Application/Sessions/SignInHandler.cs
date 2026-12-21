using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Application.Mfa;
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
/// <item>on success one committed transaction takes the account lock (I04 lock order) and either — MFA active, from the
/// flag or an active authenticator — issues a second-factor challenge bound to a browser secret and the account's current
/// stamp (no session; no quota is consumed after the password check, I04 design §5.6, §5.8), or revokes the session the
/// request carried (rotation) and stages the new one. Its failure or an ambiguous commit propagates (500); the handle or
/// the challenge is returned only after the confirmed commit.</item>
/// </list>
/// </summary>
public sealed class SignInHandler(
    IVerificationReadiness readiness,
    RequestQuota quota,
    ICredentialStore credentials,
    IPasswordVerifier passwords,
    ISessionStore sessions,
    IMfaStore mfa,
    AccountAdmission admission,
    IVerificationClock clock,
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

        var credential = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
            TransactionOutcome.Rollback(await credentials.FindAsync(email, ct).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);

        // A pending account has no password; only a confirmed account's hash is ever verified for real.
        var usableHash = credential is { EmailConfirmed: true } ? credential.PasswordHash : null;
        var verified = passwords.Verify(usableHash, command.Password!);
        if (credential is null || SignInPolicy.Decide(true, credential.EmailConfirmed, verified, mfaActive: false) == SignInDecision.Refuse)
        {
            return SignInOutcome.Refused();
        }

        // I04-SEC-01 (owner decision 2, option B): a refused admission after a correct password is exactly the invalid-credential
        // outcome — the same 401, body and headers as a wrong password — so it never discloses that the password was right.
        using var lease = admission.TryEnter(AdmissionOperation.SignIn, credential.AccountId);
        if (lease is null)
        {
            return SignInOutcome.Refused();
        }

        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            await CompleteAsync(command, credential, verified, ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The committed step after a verified password: a challenge (MFA active) or a session. Both stay bound to the security
    /// stamp read together with the verified password hash (I02): a rotation in between leaves a session or challenge that
    /// the validator or the verification refuses.
    /// </summary>
    private async Task<TransactionOutcome<SignInOutcome>> CompleteAsync(SignInCommand command, StoredCredential credential, bool verified, CancellationToken ct)
    {
        var account = await mfa.LockAccountAsync(credential.AccountId, ct).ConfigureAwait(false);
        if (account is not { EmailConfirmed: true })
        {
            return TransactionOutcome.Rollback(SignInOutcome.Refused());
        }

        var decision = SignInPolicy.Decide(true, true, verified, await MfaState.IsActiveAsync(mfa, account, ct).ConfigureAwait(false));
        if (decision == SignInDecision.SecondFactor)
        {
            var now = await clock.UtcNowAsync(ct).ConfigureAwait(false);
            var binding = RandomNumberGenerator.GetBytes(32);
            var challenge = new IssuedChallenge(Guid.CreateVersion7(), binding, now + MfaLifetimes.Challenge);
            await mfa.AddChallengeAsync(challenge.ChallengeId, account.Id, SHA256.HashData(binding), SecurityStamps.Hash(credential.SecurityStamp),
                command.RememberMe, command.PresentedSessionId, challenge.ExpiresAt, ct).ConfigureAwait(false);
            return TransactionOutcome.Commit(SignInOutcome.SecondFactor(challenge));
        }

        var created = await sessions.CreateAsync(account.Id, credential.SecurityStamp, command.RememberMe, command.PresentedSessionId, ct)
            .ConfigureAwait(false);
        return TransactionOutcome.Commit(SignInOutcome.SignedIn(created));
    }
}
