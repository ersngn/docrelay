using System.Net.Mail;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Domain.Accounts;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>Shape rules of the committed contract (RegisterRequest, TokenRequest, EmailRequest); stable field codes only.</summary>
internal static class AccountRules
{
    public static void Email<T>(IRuleBuilderInitial<T, string?> rule) =>
        rule.Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MinimumLength(3).WithErrorCode(FieldErrorCodes.TooShort)
            .MaximumLength(254).WithErrorCode(FieldErrorCodes.TooLong)
            .Must(IsEmailAddress).WithErrorCode(FieldErrorCodes.InvalidFormat);

    public static void Locale<T>(IRuleBuilderInitial<T, string?> rule) =>
        rule.Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(AccountDefaults.IsSupportedLocale).WithErrorCode(FieldErrorCodes.Invalid);

    /// <summary>
    /// A single bare ASCII address (no display name, comments, whitespace or second <c>@</c>). The contract's
    /// <c>format: email</c> is the ASCII mailbox form (internationalized addresses would be <c>idn-email</c>), and
    /// ASCII-only input is also what keeps Identity's upper-invariant normalization collision-free: non-ASCII letters
    /// such as dotless <c>ı</c>, long <c>ſ</c> or the Kelvin sign would otherwise fold onto another address's
    /// normalized email and occupy it (independent security review B1).
    /// </summary>
    public static bool IsEmailAddress(string? value) =>
        value is not null
        && value.All(char.IsAscii)
        && !value.Any(char.IsWhiteSpace)
        && value.Count(static c => c == '@') == 1
        && MailAddress.TryCreate(value, out var address)
        && string.Equals(address.Address, value, StringComparison.Ordinal)
        && address.DisplayName.Length == 0;
}

public sealed class RegisterCommandValidator : AbstractValidator<RegisterCommand>
{
    // Email-first (ADR-015 Amendment A2): only the email address and the resolved application locale.
    public RegisterCommandValidator()
    {
        AccountRules.Email(RuleFor(c => c.Email));
        AccountRules.Locale(RuleFor(c => c.Locale));
    }
}

public sealed class VerifyEmailCommandValidator : AbstractValidator<VerifyEmailCommand>
{
    // VerifyEmailRequest (ADR-015 Amendment A2): the token plus the mailbox owner's initial display name and password.
    public VerifyEmailCommandValidator()
    {
        RuleFor(c => c.Token).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MinimumLength(16).WithErrorCode(FieldErrorCodes.TooShort)
            .MaximumLength(512).WithErrorCode(FieldErrorCodes.TooLong);
        RuleFor(c => c.DisplayName).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MaximumLength(120).WithErrorCode(FieldErrorCodes.TooLong);
        // The password is never trimmed or echoed; composition rules are not part of the contract (12–128 characters).
        RuleFor(c => c.Password).Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MinimumLength(12).WithErrorCode(FieldErrorCodes.TooShort)
            .MaximumLength(128).WithErrorCode(FieldErrorCodes.TooLong);
    }
}

public sealed class ResendVerificationCommandValidator : AbstractValidator<ResendVerificationCommand>
{
    public ResendVerificationCommandValidator()
    {
        AccountRules.Email(RuleFor(c => c.Email));
        // Optional: absent means "use the account's locale".
        RuleFor(c => c.Locale).Must(AccountDefaults.IsSupportedLocale).WithErrorCode(FieldErrorCodes.Invalid).When(c => c.Locale is not null);
    }
}
