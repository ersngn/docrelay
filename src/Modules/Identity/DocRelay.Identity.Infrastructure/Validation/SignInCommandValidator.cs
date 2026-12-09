using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Sessions;
using DocRelay.Identity.Domain.Accounts;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>
/// Sign in (OpenAPI <c>LoginRequest</c>): an email in the registration format and a password of 1–128 characters, taken
/// as sent (never trimmed). A malformed request is 400 and never reaches the account quotas or a credential lookup.
/// </summary>
public sealed class SignInCommandValidator : AbstractValidator<SignInCommand>
{
    public SignInCommandValidator()
    {
        AccountValidationRules.Email(RuleFor(c => c.Email));
        RuleFor(c => c.Password).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MaximumLength(AccountRules.PasswordMaxLength).WithErrorCode(FieldErrorCodes.TooLong);
    }
}
