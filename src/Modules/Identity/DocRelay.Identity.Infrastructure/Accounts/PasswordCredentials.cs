using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts;
using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// The framework password policy for the initial activation (owner decision D8, refined by ADR-015 Amendment A4): exactly
/// what <c>UserManager.AddPasswordAsync</c> applies to the password, without its generic user-update path.
/// <list type="bullet">
/// <item>Every configured <see cref="UserManager{TUser}.PasswordValidators"/> entry runs, in order. As in
/// <c>UserManager.ValidatePasswordAsync</c>, the password is rejected when <b>any</b> validator fails, even one that
/// returns no error, and the errors of all validators are collected.</item>
/// <item>The configured <see cref="UserManager{TUser}.PasswordHasher"/> hashes it (no custom algorithm).</item>
/// </list>
/// The rest of <c>AddPasswordAsync</c> is covered elsewhere (proof in ADR-015 Amendment A4): "already has a password" by
/// the pending-account precondition and <c>users_activation_guard</c>; security and concurrency stamp rotation by
/// <see cref="AccountStore.ActivateAsync"/>; the user validators (user name and email) re-validate values that
/// activation never changes.
/// </summary>
public sealed class PasswordCredentials(UserManager<DocRelayUser> users) : IPasswordCredentials
{
    public async Task<Result<PasswordHash>> HashAsync(AccountSnapshot account, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(password);
        // What a password validator may inspect: the account's identity (never a password or profile).
        var user = new DocRelayUser { Id = account.Id, UserName = account.Email, Email = account.Email };
        var valid = true;
        var errors = new List<IdentityError>();
        foreach (var validator in users.PasswordValidators)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await validator.ValidateAsync(users, user, password).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                valid = false;
                errors.AddRange(result.Errors);
            }
        }

        return valid
            ? new PasswordHash(users.PasswordHasher.HashPassword(user, password))
            : IdentityErrorMapping.PasswordErrors(errors) ?? AccountErrors.InvalidToken;
    }
}
