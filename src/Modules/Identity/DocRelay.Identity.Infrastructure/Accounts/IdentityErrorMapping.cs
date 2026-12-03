using DocRelay.BuildingBlocks.Application.Results;
using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// Maps ASP.NET Core Identity results to the committed field errors by explicit error code (no prefix matching).
/// Codes not listed here are unexpected and are never turned into a business outcome.
/// </summary>
internal static class IdentityErrorMapping
{
    private static readonly HashSet<string> DuplicateCodes = new(StringComparer.Ordinal)
    {
        nameof(IdentityErrorDescriber.DuplicateEmail),
        nameof(IdentityErrorDescriber.DuplicateUserName),
    };

    private static readonly HashSet<string> InvalidAddressCodes = new(StringComparer.Ordinal)
    {
        nameof(IdentityErrorDescriber.InvalidEmail),
        nameof(IdentityErrorDescriber.InvalidUserName),
    };

    public static bool IsDuplicate(IdentityResult result) => result.Errors.Any(static e => DuplicateCodes.Contains(e.Code));

    /// <summary>The email field error when every failure is an address-format failure; otherwise null (unexpected).</summary>
    public static Error? AddressErrors(IdentityResult result) =>
        result.Errors.Any() && result.Errors.All(static e => InvalidAddressCodes.Contains(e.Code))
            ? Error.Validation([new FieldError("email", FieldErrorCodes.InvalidFormat)])
            : null;

    /// <summary>
    /// A failure reported by a configured password validator is a failure of field <c>password</c>, identified by its
    /// source rather than by the naming of its code: TOO_SHORT for the framework's length rule, INVALID for any other rule
    /// (framework or custom). A failure without any error is not turned into a new field error: null, and the caller
    /// answers with the safe invalid-token error, as before this refactoring.
    /// </summary>
    public static Error? PasswordErrors(IReadOnlyCollection<IdentityError> errors) =>
        errors.Count == 0
            ? null
            : Error.Validation(errors
                .Select(static e => new FieldError("password",
                    e.Code == nameof(IdentityErrorDescriber.PasswordTooShort) ? FieldErrorCodes.TooShort : FieldErrorCodes.Invalid))
                .Distinct()
                .ToList());
}
