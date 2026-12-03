using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Verification;

/// <summary>Persistence of an account's single verification-token state in the active control-plane transaction.</summary>
public interface IVerificationTokenStore
{
    /// <summary>Locks and reads the token row (after the account lock): missing, readable or unreadable.</summary>
    Task<StoredVerificationToken> ReadForUpdateAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="next"/> now, in the active transaction, as the successor of the row this store locked for
    /// the account in this transaction (an insert when there was none). <paramref name="read"/> must be what
    /// <see cref="ReadForUpdateAsync"/> returned for this account; the store never trusts it for the decision.
    /// <para>The store re-checks the transition under the locks with its own locked prior state and its own database
    /// clock reading (<c>VerificationIssuancePolicy.PermitsTransition</c>) and returns false, writing nothing, when it is
    /// refused. A mismatch between <paramref name="read"/> and the locked row is a caller error and throws.</para>
    /// <para>The write flushes the context immediately (statement order is part of the contract), so callers stage
    /// nothing else in it before calling.</para>
    /// </summary>
    Task<bool> SaveAsync(Guid accountId, StoredVerificationToken read, VerificationTokenState next, CancellationToken cancellationToken);
}
