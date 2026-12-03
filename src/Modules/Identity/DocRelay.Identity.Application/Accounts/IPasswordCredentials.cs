using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// The framework password policy: every configured ASP.NET Core Identity password validator, then the framework
/// password hasher. A rejected password is a validation error on field <c>password</c>.
/// </summary>
public interface IPasswordCredentials
{
    Task<Result<PasswordHash>> HashAsync(AccountSnapshot account, string password, CancellationToken cancellationToken);
}
