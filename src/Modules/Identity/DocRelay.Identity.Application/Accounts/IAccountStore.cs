namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// Persistence of global accounts inside the active control-plane transaction, on exactly the columns the control role
/// is granted. Implemented with ASP.NET Core Identity and EF Core in Infrastructure.
/// </summary>
public interface IAccountStore
{
    /// <summary>The account with this email (framework normalization), if any. Read only; takes no lock.</summary>
    Task<AccountSnapshot?> FindByEmailAsync(string email, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the account row for the rest of the transaction and reads it (lock order: always the account before its
    /// token). Null when no such account exists.
    /// </summary>
    Task<AccountSnapshot?> ReadForUpdateAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Whether the account exists and is confirmed — an unlocked read (I04-SEC-01 §12 V-1; confirmation is monotonic).</summary>
    Task<bool> IsConfirmedAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Creates a pending account (no password, no display name, unconfirmed) with the framework's user validation.</summary>
    Task<PendingAccountCreation> CreatePendingAsync(NewPendingAccount account, CancellationToken cancellationToken);

    /// <summary>
    /// Applies the initial activation; false when the account is no longer pending with the expected stamp. Only the
    /// VerifyEmail use case calls it, after consuming a valid token (architecture test).
    /// </summary>
    Task<bool> ActivateAsync(AccountActivation activation, CancellationToken cancellationToken);
}
