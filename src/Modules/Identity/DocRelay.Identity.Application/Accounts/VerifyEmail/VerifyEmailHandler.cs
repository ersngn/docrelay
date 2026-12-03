using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Verification;

namespace DocRelay.Identity.Application.Accounts.VerifyEmail;

/// <summary>
/// VerifyEmail = activation (ADR-015 Amendment A2). In one control-plane transaction: lock the account, lock and read its
/// token, read the database clock, check the token (active, unexpired, known key, digest), consume it, apply the
/// framework password policy and hash, then activate (password, display name, confirmation, new stamps) in one
/// statement that <c>users_activation_guard</c> accepts only as the pending → confirmed transition. Anything else rolls
/// back, so the token stays usable. No session, workspace or sign-in.
/// </summary>
public sealed class VerifyEmailHandler(
    IVerificationReadiness readiness,
    IVerificationTokenService tokenService,
    IAccountStore accounts,
    IVerificationTokenStore tokens,
    IVerificationClock clock,
    IPasswordCredentials passwords,
    IControlPlaneTransaction transaction) : ICommandHandler<VerifyEmailCommand, Acknowledgement>
{
    private static readonly Result<Acknowledgement> Invalid = AccountErrors.InvalidToken;

    public async Task<Result<Acknowledgement>> HandleAsync(VerifyEmailCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!readiness.CanVerify)
        {
            return AccountErrors.Unavailable;
        }

        if (!tokenService.TryReadAccountId(command.Token, out var accountId))
        {
            return Invalid;
        }

        // No control-plane user: activation writes no outbound row, and the token's account id is only a lookup key.
        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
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
            return activated
                ? TransactionOutcome.Commit(Result<Acknowledgement>.Success(Acknowledgement.Instance))
                : TransactionOutcome.Rollback(Invalid);
        }, cancellationToken).ConfigureAwait(false);
    }
}
