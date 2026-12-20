using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Domain.Mfa;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>The two second-factor shapes (I04 design §5.5, §7): exactly 6 digits or exactly 12 Base64URL characters.</summary>
internal static class SecondFactorRules
{
    public static void Code<T>(IRuleBuilderInitial<T, string?> rule) =>
        rule.Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(static c => SecondFactorShape.IsTotp(c) || SecondFactorShape.IsRecoveryCode(c)).WithErrorCode(FieldErrorCodes.InvalidFormat);
}

/// <summary><c>verifySignInMfa</c> (OpenAPI <c>MfaCode</c>): a challenge id and one second-factor shape.</summary>
public sealed class VerifySignInMfaCommandValidator : AbstractValidator<VerifySignInMfaCommand>
{
    public VerifySignInMfaCommandValidator()
    {
        RuleFor(c => c.ChallengeId).Must(static id => id is { } g && g != Guid.Empty).WithErrorCode(FieldErrorCodes.Required);
        SecondFactorRules.Code(RuleFor(c => c.Code));
    }
}

/// <summary><c>confirmMfa</c> (OpenAPI <c>MfaConfirm</c>): the setup id and a 6-digit code of the pending secret.</summary>
public sealed class ConfirmMfaCommandValidator : AbstractValidator<ConfirmMfaCommand>
{
    public ConfirmMfaCommandValidator()
    {
        RuleFor(c => c.SetupId).Must(static id => id is { } g && g != Guid.Empty).WithErrorCode(FieldErrorCodes.Required);
        RuleFor(c => c.Code).Cascade(CascadeMode.Stop).NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(SecondFactorShape.IsTotp).WithErrorCode(FieldErrorCodes.InvalidFormat);
    }
}

/// <summary><c>disableMfa</c> (OpenAPI <c>DisableMfaRequest</c>): one second-factor shape.</summary>
public sealed class DisableMfaCommandValidator : AbstractValidator<DisableMfaCommand>
{
    public DisableMfaCommandValidator() => SecondFactorRules.Code(RuleFor(c => c.Code));
}

/// <summary>
/// <c>stepUp</c> (OpenAPI <c>StepUpRequest</c>, CR-I04-01): an action of the closed table, its resource exactly as the
/// action's rule says (required or forbidden — never a wildcard), a password of 1–128 characters, an optional
/// second-factor shape.
/// </summary>
public sealed class StepUpCommandValidator : AbstractValidator<StepUpCommand>
{
    public StepUpCommandValidator()
    {
        RuleFor(c => c.Action).Must(static a => StepUpActions.Default.Find(a) is not null).WithErrorCode(FieldErrorCodes.Invalid);
        RuleFor(c => c.ResourceId)
            .Must(static (c, r) => StepUpActions.Default.Find(c.Action) is not { } rule || StepUpActions.ResourceAllowed(rule, r))
            .WithErrorCode(FieldErrorCodes.Invalid);
        RuleFor(c => c.Password).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MaximumLength(AccountRules.PasswordMaxLength).WithErrorCode(FieldErrorCodes.TooLong);
        When(c => c.MfaCode is not null, () => SecondFactorRules.Code(RuleFor(c => c.MfaCode)));
    }
}
