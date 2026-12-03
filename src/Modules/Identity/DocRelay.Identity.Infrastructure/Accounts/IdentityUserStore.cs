using System.Security.Claims;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// The minimal ASP.NET Core Identity user store <c>UserManager.CreateAsync</c> needs (owner decision D8): create a
/// pending account through EF Core, and the lookups the framework's user validator uses for uniqueness. It is not a
/// general user store and not a replacement for the EF Identity store:
/// <list type="bullet">
/// <item>The lookups return users holding exactly the columns the control role may read (id, user names, emails,
/// confirmation, stamps, locale); every other property is not loaded. They serve the framework's own validation and its
/// fail-closed update path only and are never handed to application code (which reads <c>AccountSnapshot</c> through
/// <see cref="AccountStore"/>).</item>
/// <item>Every other operation (update, delete, claims, logins, tokens, queryable users) throws
/// <see cref="NotSupportedException"/>; it never reports success. Activation is <see cref="AccountStore.ActivateAsync"/>.</item>
/// </list>
/// </summary>
public sealed class IdentityUserStore(IdentityModuleDbContext db, IdentityErrorDescriber describer)
    : UserStoreBase<DocRelayUser, Guid, IdentityUserClaim<Guid>, IdentityUserLogin<Guid>, IdentityUserToken<Guid>>(describer)
{
    private const string UniqueViolation = "23505";

    public override IQueryable<DocRelayUser> Users => throw Unsupported();

    /// <summary>
    /// Inserts a pending account: the model never inserts confirmation, password or display name (nor any other
    /// ungranted column), so they take their database defaults.
    /// </summary>
    public override async Task<IdentityResult> CreateAsync(DocRelayUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();
        if (user.EmailConfirmed || user.PasswordHash is not null || user.DisplayName is not null)
        {
            // A credential chosen before the mailbox owner proved control would be account pre-hijacking.
            throw Unsupported();
        }

        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return IdentityResult.Success;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: UniqueViolation })
        {
            // A concurrent registration won the race for this normalized email or user name. The transaction is aborted;
            // the caller rolls it back and answers like any existing account (no database detail leaks).
            return IdentityResult.Failed(ErrorDescriber.DuplicateEmail(user.Email ?? ""));
        }
    }

    public override Task<IdentityResult> UpdateAsync(DocRelayUser user, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task<IdentityResult> DeleteAsync(DocRelayUser user, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task<DocRelayUser?> FindByIdAsync(string userId, CancellationToken cancellationToken = default) =>
        Guid.TryParse(userId, out var id) ? FindUserAsync(id, cancellationToken) : Task.FromResult<DocRelayUser?>(null);

    public override Task<DocRelayUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken = default) =>
        FindIdentityAsync(db.Users.Where(u => u.NormalizedUserName == normalizedUserName), cancellationToken);

    public override Task<DocRelayUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default) =>
        FindIdentityAsync(db.Users.Where(u => u.NormalizedEmail == normalizedEmail), cancellationToken);

    protected override Task<DocRelayUser?> FindUserAsync(Guid userId, CancellationToken cancellationToken) =>
        FindIdentityAsync(db.Users.Where(u => u.Id == userId), cancellationToken);

    public override Task<IList<Claim>> GetClaimsAsync(DocRelayUser user, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task AddClaimsAsync(DocRelayUser user, IEnumerable<Claim> claims, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task ReplaceClaimAsync(DocRelayUser user, Claim claim, Claim newClaim, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task RemoveClaimsAsync(DocRelayUser user, IEnumerable<Claim> claims, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task<IList<DocRelayUser>> GetUsersForClaimAsync(Claim claim, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task AddLoginAsync(DocRelayUser user, UserLoginInfo login, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task RemoveLoginAsync(DocRelayUser user, string loginProvider, string providerKey, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task<IList<UserLoginInfo>> GetLoginsAsync(DocRelayUser user, CancellationToken cancellationToken = default) => throw Unsupported();

    protected override Task<IdentityUserLogin<Guid>?> FindUserLoginAsync(Guid userId, string loginProvider, string providerKey, CancellationToken cancellationToken) => throw Unsupported();

    protected override Task<IdentityUserLogin<Guid>?> FindUserLoginAsync(string loginProvider, string providerKey, CancellationToken cancellationToken) => throw Unsupported();

    // Verification-token state is VerificationTokenStore's, never the framework token API.
    protected override Task<IdentityUserToken<Guid>?> FindTokenAsync(DocRelayUser user, string loginProvider, string name, CancellationToken cancellationToken) => throw Unsupported();

    protected override Task AddUserTokenAsync(IdentityUserToken<Guid> token) => throw Unsupported();

    protected override Task RemoveUserTokenAsync(IdentityUserToken<Guid> token) => throw Unsupported();

    private static NotSupportedException Unsupported() => new("This Identity store operation is not supported (fail closed).");

    /// <summary>The granted columns only (never <c>password_hash</c>), for the framework's own validation.</summary>
    private static Task<DocRelayUser?> FindIdentityAsync(IQueryable<DocRelayUser> query, CancellationToken cancellationToken) =>
        query.AsNoTracking()
            .Select(u => new DocRelayUser
            {
                Id = u.Id,
                UserName = u.UserName,
                NormalizedUserName = u.NormalizedUserName,
                Email = u.Email,
                NormalizedEmail = u.NormalizedEmail,
                EmailConfirmed = u.EmailConfirmed,
                SecurityStamp = u.SecurityStamp,
                ConcurrencyStamp = u.ConcurrencyStamp,
                Locale = u.Locale,
            })
            .SingleOrDefaultAsync(cancellationToken);
}
