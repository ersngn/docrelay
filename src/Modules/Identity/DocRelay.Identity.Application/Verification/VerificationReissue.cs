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
/// otherwise it rolls back, and the decoy runs after the transaction.</item>
/// </list>
/// Every outcome is the same acknowledgement. It never changes a confirmed account and never sets a password.
/// </summary>
public sealed class VerificationReissue(
    IAccountStore accounts, IControlPlaneTransaction transaction, VerificationIssuer issuer, IEnumerationDecoy decoy)
{
    public Task<AccountSnapshot?> FindAsync(string email, CancellationToken cancellationToken) =>
        transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
            TransactionOutcome.Rollback(await accounts.FindByEmailAsync(email, ct).ConfigureAwait(false)), cancellationToken);

    public async Task<Result<Acknowledgement>> ReissueAsync(
        AccountSnapshot? found, string? requestedLocale, ReissueTrigger trigger, CancellationToken cancellationToken)
    {
        var target = found is { IsPending: true } ? found.Id : Guid.CreateVersion7();
        var issued = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(target), async ct =>
        {
            var account = await accounts.ReadForUpdateAsync(target, ct).ConfigureAwait(false);
            return Outcome(await issuer.IssueIfAllowedAsync(target, account, requestedLocale, trigger, ct).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
        return Acknowledge(issued);
    }

    /// <summary>Commit an issuance; roll back every other decision. The value says whether a token was issued.</summary>
    public static TransactionOutcome<bool> Outcome(IssuanceDecision decision) =>
        decision == IssuanceDecision.Issue ? TransactionOutcome.Commit(true) : TransactionOutcome.Rollback(false);

    /// <summary>
    /// After the transaction has ended (row locks released, as before A4): the decoy for every path that issued nothing,
    /// and the same acknowledgement for every path.
    /// </summary>
    public Result<Acknowledgement> Acknowledge(bool issued)
    {
        if (!issued)
        {
            decoy.Run();
        }

        return Result<Acknowledgement>.Success(Acknowledgement.Instance);
    }
}
