using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Verification;

/// <summary>
/// The enumeration-safe reissue for an existing email (Register of an existing address, ResendVerification), in two
/// deliberate control-plane transactions (owner decision Q5):
/// <list type="number">
/// <item>an unscoped, read-only lookup (no <c>app.user_id</c>), always rolled back;</item>
/// <item>a transaction scoped to the found pending account, or to a fresh server-generated id that matches no row when
/// the email is unknown or confirmed, so every state runs the same statements. It commits only when a token is issued;
/// otherwise it rolls back and runs the decoy.</item>
/// </list>
/// Every outcome is the same acknowledgement. It never changes a confirmed account and never sets a password.
/// </summary>
public sealed class VerificationReissue(
    IAccountStore accounts, IControlPlaneTransaction transaction, VerificationIssuer issuer, IEnumerationDecoy decoy)
{
    public Task<AccountSnapshot?> FindAsync(string email, CancellationToken cancellationToken) =>
        transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            TransactionOutcome.Rollback(await accounts.FindByEmailAsync(email, ct).ConfigureAwait(false)), cancellationToken);

    public Task<Result<Acknowledgement>> ReissueAsync(
        AccountSnapshot? found, string? requestedLocale, ReissueTrigger trigger, CancellationToken cancellationToken)
    {
        var target = found is { IsPending: true } ? found.Id : Guid.CreateVersion7();
        return transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(target), async ct =>
        {
            var account = await accounts.LockAsync(target, ct).ConfigureAwait(false);
            var decision = await issuer.IssueIfAllowedAsync(target, account, requestedLocale, trigger, ct).ConfigureAwait(false);
            return Acknowledged(decision);
        }, cancellationToken);
    }

    /// <summary>Commit an issuance; roll back (and run the decoy) for every other decision. Same answer either way.</summary>
    internal TransactionOutcome<Result<Acknowledgement>> Acknowledged(IssuanceDecision decision)
    {
        if (decision == IssuanceDecision.Issue)
        {
            return TransactionOutcome.Commit(Result<Acknowledgement>.Success(Acknowledgement.Instance));
        }

        decoy.Run();
        return TransactionOutcome.Rollback(Result<Acknowledgement>.Success(Acknowledgement.Instance));
    }
}
