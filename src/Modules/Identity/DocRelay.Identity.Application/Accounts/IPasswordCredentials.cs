using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// The framework password policy: every configured ASP.NET Core Identity password validator, then the framework
/// password hasher. A rejected password is a validation failure whose field errors are on <c>password</c>; a rejection
/// that carries no framework error has no field errors (the use case decides how to answer it).
/// </summary>
public interface IPasswordCredentials
{
    Task<Result<PasswordHash>> HashAsync(AccountSnapshot account, string password, CancellationToken cancellationToken);
}
