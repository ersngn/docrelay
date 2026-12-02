using System.Runtime.CompilerServices;
using System.Security.Claims;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// The narrowly scoped ASP.NET Core Identity persistence adapter (owner decision D8), on the framework's
/// <see cref="UserStoreBase{TUser,TKey,TUserClaim,TUserLogin,TUserToken}"/> and the module's own context. It is not a
/// replacement for the EF Identity store.
/// <para><b>Supported (I01-T01, ADR-015 Amendment A2):</b> create a <b>pending</b> account (no password, no display name,
/// unconfirmed); find by id, normalized user name and normalized email; the one initial activation (pending → confirmed
/// with the verifier's password hash, display name and new stamps, in one statement); stamp-only updates. The database
/// enforces the same rule (<c>users_activation_guard</c>, grants). All other state uses the base class's in-memory
/// setters and is never persisted.</para>
/// <para><b>Rules:</b> reads project only the granted columns (never <c>password_hash</c>, never a full entity); writes
/// are explicit parameterized statements on exactly the granted columns; everything runs in the active control-plane
/// transaction, which only the owning command commits. Every unsupported operation (claims, logins, external
/// authentication, token removal, deletion, queryable users) throws <see cref="NotSupportedException"/>: it never
/// reports success. I02 extends this surface under its own privilege review (password verification needs a reviewed
/// <c>password_hash</c> read path; lockout needs its columns).</para>
/// </summary>
public sealed class IdentityUserStore(IdentityModuleDbContext db, IdentityErrorDescriber describer)
    : UserStoreBase<DocRelayUser, Guid, IdentityUserClaim<Guid>, IdentityUserLogin<Guid>, IdentityUserToken<Guid>>(describer)
{
    private const string UniqueViolation = "23505";

    // What each loaded account looked like, so UpdateAsync can refuse any change it does not persist (shared by the
    // store instances of one process; weak keys, so loaded users are never kept alive).
    private static readonly ConditionalWeakTable<DocRelayUser, LoadedAccount> Loaded = new();

    private sealed record LoadedAccount(string Unpersisted, bool Confirmed);

    public override IQueryable<DocRelayUser> Users => throw Unsupported();

    public override async Task<IdentityResult> CreateAsync(DocRelayUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // A pending account only: confirmation, password and display name are not inserted (the control role cannot
            // insert them; they default to false/NULL). Anything else here would be a credential chosen before the mailbox
            // owner proved control (account pre-hijacking).
            if (user.EmailConfirmed || user.PasswordHash is not null || user.DisplayName is not null)
            {
                throw Unsupported();
            }

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO identity.users
                  (id, user_name, normalized_user_name, email, normalized_email, security_stamp, concurrency_stamp,
                   phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone)
                VALUES ({user.Id}, {user.UserName}, {user.NormalizedUserName}, {user.Email}, {user.NormalizedEmail}, {user.SecurityStamp},
                        {user.ConcurrencyStamp}, {user.PhoneNumberConfirmed}, {user.TwoFactorEnabled}, {user.LockoutEnabled},
                        {user.AccessFailedCount}, {user.Locale}, {user.TimeZone})
                """, cancellationToken).ConfigureAwait(false);
            return IdentityResult.Success;
        }
        catch (PostgresException ex) when (ex.SqlState == UniqueViolation)
        {
            // A concurrent registration won the race for this normalized email or user name. The transaction is now
            // aborted; the caller rolls it back and answers like any existing account (no EF or database detail leaks).
            return IdentityResult.Failed(ErrorDescriber.DuplicateEmail(user.Email ?? ""));
        }
    }

    public override async Task<IdentityResult> UpdateAsync(DocRelayUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();

        // Only the confirmation transition and its stamps are persisted. Any other change (lockout, failed-access count,
        // email, user name, password, phone, 2FA, profile) would otherwise be reported as saved while it is dropped, so it
        // fails closed instead (independent security review S3; I02 extends this under its own privilege review).
        if (!Loaded.TryGetValue(user, out var loaded) || loaded.Unpersisted != Unpersisted(user))
        {
            throw Unsupported();
        }

        var previous = user.ConcurrencyStamp;
        var next = Guid.NewGuid().ToString();
        int updated;
        if (!loaded.Confirmed && user.EmailConfirmed)
        {
            // The one initial activation, in one statement (users_activation_guard rejects anything else).
            if (user.PasswordHash is null || string.IsNullOrWhiteSpace(user.DisplayName))
            {
                throw Unsupported();
            }

            updated = await db.Database.ExecuteSqlAsync($"""
                UPDATE identity.users
                SET email_confirmed = true, password_hash = {user.PasswordHash}, display_name = {user.DisplayName},
                    security_stamp = {user.SecurityStamp}, concurrency_stamp = {next}
                WHERE id = {user.Id} AND email_confirmed = false AND concurrency_stamp IS NOT DISTINCT FROM {previous}
                """, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Stamps only. A password or profile is never written outside the activation, and never for a confirmed
            // account (the loaded projection does not even know its password hash).
            if (user.EmailConfirmed != loaded.Confirmed || user.PasswordHash is not null || user.DisplayName is not null)
            {
                throw Unsupported();
            }

            updated = await db.Database.ExecuteSqlAsync($"""
                UPDATE identity.users
                SET security_stamp = {user.SecurityStamp}, concurrency_stamp = {next}
                WHERE id = {user.Id} AND concurrency_stamp IS NOT DISTINCT FROM {previous}
                """, cancellationToken).ConfigureAwait(false);
        }

        if (updated != 1)
        {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }

        user.ConcurrencyStamp = next;
        return IdentityResult.Success;
    }

    public override Task<IdentityResult> DeleteAsync(DocRelayUser user, CancellationToken cancellationToken = default) => throw Unsupported();

    public override Task<DocRelayUser?> FindByIdAsync(string userId, CancellationToken cancellationToken = default) =>
        Guid.TryParse(userId, out var id) ? FindUserAsync(id, cancellationToken) : Task.FromResult<DocRelayUser?>(null);

    public override Task<DocRelayUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken = default) =>
        FindAsync(db.Users.Where(u => u.NormalizedUserName == normalizedUserName), cancellationToken);

    public override Task<DocRelayUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default) =>
        FindAsync(db.Users.Where(u => u.NormalizedEmail == normalizedEmail), cancellationToken);

    protected override Task<DocRelayUser?> FindUserAsync(Guid userId, CancellationToken cancellationToken) =>
        FindAsync(db.Users.Where(u => u.Id == userId), cancellationToken);

    /// <summary>
    /// Locks the account row for the rest of the transaction (verification and resend serialize per account, always
    /// locking the account before its token row). False when it does not exist.
    /// </summary>
    public async Task<bool> LockAsync(Guid userId, CancellationToken cancellationToken)
    {
        var found = await db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM identity.users WHERE id = {userId} FOR UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.Count == 1;
    }

    // ---- unsupported in I01-T01: fail closed, never a silent success ----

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

    // Persistent tokens go through EmailVerificationTokens (state replacement, no DELETE), never the base token API.
    protected override Task<IdentityUserToken<Guid>?> FindTokenAsync(DocRelayUser user, string loginProvider, string name, CancellationToken cancellationToken) => throw Unsupported();

    protected override Task AddUserTokenAsync(IdentityUserToken<Guid> token) => throw Unsupported();

    protected override Task RemoveUserTokenAsync(IdentityUserToken<Guid> token) => throw Unsupported();

    private static NotSupportedException Unsupported() => new("This Identity store operation is not supported in I01-T01 (fail closed).");

    private static async Task<DocRelayUser?> FindAsync(IQueryable<DocRelayUser> query, CancellationToken cancellationToken)
    {
        // Only granted columns; the projection never reads password_hash or other ungranted columns.
        var row = await query.Select(u => new
        {
            u.Id, u.UserName, u.NormalizedUserName, u.Email, u.NormalizedEmail, u.EmailConfirmed, u.SecurityStamp, u.ConcurrencyStamp, u.Locale,
        }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var user = new DocRelayUser
        {
            Id = row.Id,
            UserName = row.UserName,
            NormalizedUserName = row.NormalizedUserName,
            Email = row.Email,
            NormalizedEmail = row.NormalizedEmail,
            EmailConfirmed = row.EmailConfirmed,
            SecurityStamp = row.SecurityStamp,
            ConcurrencyStamp = row.ConcurrencyStamp,
            Locale = row.Locale,
        };
        Loaded.AddOrUpdate(user, new LoadedAccount(Unpersisted(user), user.EmailConfirmed));
        return user;
    }

    /// <summary>Every field UpdateAsync never writes: it must still equal its loaded value.</summary>
    private static string Unpersisted(DocRelayUser u) => string.Join('\u001f',
        u.UserName, u.NormalizedUserName, u.Email, u.NormalizedEmail, u.PhoneNumber, u.PhoneNumberConfirmed,
        u.TwoFactorEnabled, u.LockoutEnd?.UtcTicks, u.LockoutEnabled, u.AccessFailedCount, u.Locale, u.TimeZone);
}
