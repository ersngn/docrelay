using System.Diagnostics.CodeAnalysis;

namespace DocRelay.Identity.Domain.Accounts;

/// <summary>
/// The account rules shared by validation, the framework adapters and persistence (committed API contract and
/// Database Design §08). One source for every limit: no other layer repeats these numbers.
/// </summary>
public static class AccountRules
{
    /// <summary>Supported application locales (TR/EN). Never used to infer country, currency, region or time zone.</summary>
    public static IReadOnlyList<string> Locales { get; } = ["tr", "en"];

    /// <summary>Every new account starts in UTC; the user may change it later.</summary>
    public const string DefaultTimeZone = "UTC";

    public const int EmailMinLength = 3;

    /// <summary>RFC 5321 path limit for an address (the column is 256 wide).</summary>
    public const int EmailMaxLength = 254;

    /// <summary>The committed password policy: 12–128 characters, no composition rules.</summary>
    public const int PasswordMinLength = 12;

    public const int PasswordMaxLength = 128;

    /// <summary>The API limit; the column (Database Design §08) is wider, 160, by design.</summary>
    public const int DisplayNameMaxLength = 120;

    public static bool IsSupportedLocale([NotNullWhen(true)] string? locale) => locale is not null && Locales.Contains(locale, StringComparer.Ordinal);
}
