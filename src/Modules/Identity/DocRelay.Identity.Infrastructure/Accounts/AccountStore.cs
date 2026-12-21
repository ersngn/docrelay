using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// Global accounts on the control role's exact grants (ADR-015 Amendment A2 grant matrix), inside the active
/// control-plane transaction:
/// <list type="bullet">
/// <item><b>Lookup:</b> an EF projection of granted columns only (never <c>password_hash</c>), no tracking.</item>
/// <item><b>Lock:</b> the one row-lock statement of this store (EF Core has no row-lock operator), projecting the same
/// granted columns.</item>
/// <item><b>Create:</b> <c>UserManager.CreateAsync</c> (framework normalization, user validation, security stamp), persisted
/// by <see cref="IdentityUserStore"/> through EF Core.</item>
/// <item><b>Activate:</b> one EF <c>ExecuteUpdate</c>: confirmation, password hash, display name and both stamps, only
/// while the account is pending with the expected concurrency stamp. <c>users_activation_guard</c> accepts nothing
/// else.</item>
/// </list>
/// </summary>
public sealed class AccountStore(IdentityModuleDbContext db, UserManager<DocRelayUser> users) : IAccountStore
{
    public Task<AccountSnapshot?> FindByEmailAsync(string email, CancellationToken cancellationToken)
    {
        var normalized = users.NormalizeEmail(email);
        return db.Users.AsNoTracking()
            .Where(u => u.NormalizedEmail == normalized)
            .Select(u => new AccountSnapshot(u.Id, u.Email!, u.EmailConfirmed, u.Locale, u.ConcurrencyStamp))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<AccountSnapshot?> ReadForUpdateAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<LockedAccountRow>($"""
            SELECT id AS "Id", email AS "Email", email_confirmed AS "EmailConfirmed", locale AS "Locale", concurrency_stamp AS "ConcurrencyStamp"
            FROM identity.users WHERE id = {accountId}
            FOR UPDATE
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows is [var row] ? new AccountSnapshot(row.Id, row.Email, row.EmailConfirmed, row.Locale, row.ConcurrencyStamp) : null;
    }

    public Task<bool> IsConfirmedAsync(Guid accountId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == accountId && u.EmailConfirmed, cancellationToken);

    public async Task<PendingAccountCreation> CreatePendingAsync(NewPendingAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        cancellationToken.ThrowIfCancellationRequested();
        var user = new DocRelayUser
        {
            Id = account.Id,
            UserName = account.Email,
            Email = account.Email,
            Locale = account.Locale,
            TimeZone = account.TimeZone,
        };
        var created = await users.CreateAsync(user).ConfigureAwait(false);
        if (created.Succeeded)
        {
            return PendingAccountCreation.Created(new AccountSnapshot(user.Id, user.Email, false, user.Locale, user.ConcurrencyStamp));
        }

        if (IdentityErrorMapping.IsDuplicate(created))
        {
            return PendingAccountCreation.Duplicate;
        }

        return IdentityErrorMapping.AddressErrors(created) is { } error
            ? PendingAccountCreation.Rejected(error)
            : throw new InvalidOperationException("Account creation failed unexpectedly.");
    }

    public async Task<bool> ActivateAsync(AccountActivation activation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activation);
        var securityStamp = SecurityStamps.New();
        var concurrencyStamp = Guid.NewGuid().ToString();
        var passwordHash = activation.PasswordHash.Value;
        var updated = await db.Users
            .Where(u => u.Id == activation.AccountId && !u.EmailConfirmed && u.ConcurrencyStamp == activation.ExpectedConcurrencyStamp)
            .ExecuteUpdateAsync(set => set
                .SetProperty(u => u.EmailConfirmed, true)
                .SetProperty(u => u.PasswordHash, passwordHash)
                .SetProperty(u => u.DisplayName, activation.DisplayName)
                .SetProperty(u => u.SecurityStamp, securityStamp)
                .SetProperty(u => u.ConcurrencyStamp, concurrencyStamp), cancellationToken)
            .ConfigureAwait(false);
        return updated == 1;
    }

    private sealed record LockedAccountRow(Guid Id, string Email, bool EmailConfirmed, string Locale, string? ConcurrencyStamp)
    {
        public override string ToString() => $"{nameof(LockedAccountRow)} {{ redacted }}";
    }
}
