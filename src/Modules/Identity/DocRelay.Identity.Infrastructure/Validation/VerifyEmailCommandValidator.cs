using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Domain.Verification;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>
/// VerifyEmailRequest (ADR-015 Amendments A2 and A5): the token, the mailbox owner's initial display name and password,
/// and the consent fields. Shape only: whether a version is the published one is decided by the use case.
/// </summary>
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

        // Acceptance is an explicit true; absent, null and false are the same missing acceptance.
        RuleFor(c => c.AcceptTerms).Must(static accepted => accepted == true).WithErrorCode(FieldErrorCodes.Required);
        Version(RuleFor(c => c.TermsVersion));
        // The language the page was shown in; never defaulted, because it becomes part of the record.
        AccountValidationRules.Locale(RuleFor(c => c.Locale));
        Version(RuleFor(c => c.MarketingConsentVersion)).When(static c => c.MarketingConsent == true);
    }

    private static IRuleBuilderOptions<VerifyEmailCommand, string?> Version(IRuleBuilderInitial<VerifyEmailCommand, string?> rule) =>
        rule.Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MaximumLength(ConsentRules.VersionMaxLength).WithErrorCode(FieldErrorCodes.TooLong)
            .Must(ConsentRules.IsVersion).WithErrorCode(FieldErrorCodes.InvalidFormat);
}
