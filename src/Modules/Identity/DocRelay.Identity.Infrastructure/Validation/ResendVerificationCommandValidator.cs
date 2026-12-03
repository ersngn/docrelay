using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Domain.Accounts;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

public sealed class ResendVerificationCommandValidator : AbstractValidator<ResendVerificationCommand>
{
    public ResendVerificationCommandValidator()
    {
        AccountValidationRules.Email(RuleFor(c => c.Email));
        // Optional: absent means "use the account's locale".
        RuleFor(c => c.Locale).Must(AccountRules.IsSupportedLocale).WithErrorCode(FieldErrorCodes.Invalid).When(c => c.Locale is not null);
    }
}
