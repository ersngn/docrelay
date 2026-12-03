using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Verification;

/// <summary>Persistence of an account's single verification-token state in the active control-plane transaction.</summary>
public interface IVerificationTokenStore
{
    /// <summary>Locks and reads the token row (after the account lock): missing, readable or unreadable.</summary>
    Task<StoredVerificationToken> ReadForUpdateAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="next"/> now, in the active transaction, replacing exactly the state <paramref name="read"/>
    /// returned (an insert when it was missing). The write is conditional on that state still being stored; a mismatch
    /// throws and the transaction rolls back. An unreadable state is never replaced.
    /// </summary>
    Task SaveAsync(Guid accountId, StoredVerificationToken read, VerificationTokenState next, CancellationToken cancellationToken);
}
