namespace DocRelay.Identity.Domain.Accounts;

/// <summary>Global account rules that do not depend on any framework (I01-T01, owner decisions D4/D5).</summary>
public static class AccountDefaults
{
    /// <summary>
    /// Technical default time zone of a new global account (owner decision D4): <c>UTC</c>. It is never derived from
    /// the locale, the IP address or geography; the user changes it later. Workspace time zones are W01 scope.
    /// </summary>
    public const string TimeZone = "UTC";

    /// <summary>The supported locales (API <c>Locale</c>: <c>tr</c>, <c>en</c>).</summary>
    public static IReadOnlyList<string> Locales { get; } = ["tr", "en"];

    public static bool IsSupportedLocale(string? locale) => locale is "tr" or "en";
}
