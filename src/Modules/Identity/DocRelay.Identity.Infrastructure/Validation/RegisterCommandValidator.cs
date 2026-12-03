using DocRelay.Identity.Application.Accounts.Register;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>Email-first (ADR-015 Amendment A2): only the email address and the resolved application locale.</summary>
public sealed class RegisterCommandValidator : AbstractValidator<RegisterCommand>
{
    public RegisterCommandValidator()
    {
        AccountValidationRules.Email(RuleFor(c => c.Email));
        AccountValidationRules.Locale(RuleFor(c => c.Locale));
    }
}
