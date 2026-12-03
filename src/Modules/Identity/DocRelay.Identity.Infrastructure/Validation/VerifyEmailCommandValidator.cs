using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Domain.Verification;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>VerifyEmailRequest (ADR-015 Amendment A2): the token plus the mailbox owner's initial display name and password.</summary>
public sealed class VerifyEmailCommandValidator : AbstractValidator<VerifyEmailCommand>
{
    public VerifyEmailCommandValidator()
    {
        RuleFor(c => c.Token).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MinimumLength(VerificationRules.TokenMinLength).WithErrorCode(FieldErrorCodes.TooShort)
            .MaximumLength(VerificationRules.TokenMaxLength).WithErrorCode(FieldErrorCodes.TooLong);
        RuleFor(c => c.DisplayName).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MaximumLength(AccountRules.DisplayNameMaxLength).WithErrorCode(FieldErrorCodes.TooLong);
        // The password is never trimmed or echoed; composition rules are not part of the contract.
        RuleFor(c => c.Password).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MinimumLength(AccountRules.PasswordMinLength).WithErrorCode(FieldErrorCodes.TooShort)
            .MaximumLength(AccountRules.PasswordMaxLength).WithErrorCode(FieldErrorCodes.TooLong);
    }
}
