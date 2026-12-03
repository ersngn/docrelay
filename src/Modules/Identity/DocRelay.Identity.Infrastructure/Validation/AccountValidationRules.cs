using System.Net.Mail;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Domain.Accounts;
using FluentValidation;

namespace DocRelay.Identity.Infrastructure.Validation;

/// <summary>The shared request rules of the account commands (limits from <see cref="AccountRules"/>).</summary>
internal static class AccountValidationRules
{
    public static void Email<T>(IRuleBuilderInitial<T, string?> rule) =>
        rule.Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .MinimumLength(AccountRules.EmailMinLength).WithErrorCode(FieldErrorCodes.TooShort)
            .MaximumLength(AccountRules.EmailMaxLength).WithErrorCode(FieldErrorCodes.TooLong)
            .Must(IsEmailAddress).WithErrorCode(FieldErrorCodes.InvalidFormat);

    public static void Locale<T>(IRuleBuilderInitial<T, string?> rule) =>
        rule.Cascade(CascadeMode.Stop)
            .NotEmpty().WithErrorCode(FieldErrorCodes.Required)
            .Must(AccountRules.IsSupportedLocale).WithErrorCode(FieldErrorCodes.Invalid);

    /// <summary>
    /// A single plain ASCII address: no display name, whitespace or comments, exactly one '@'. ASCII-only because the
    /// framework's upper-invariant normalizer folds some non-ASCII letters onto ASCII ones (it does not fold dotless ı),
    /// which would let two distinct inputs normalize to one account.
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
