using System.Globalization;
using System.Text;

namespace DocRelay.Workspaces.Domain.Workspaces;

/// <summary>Outcome of a workspace field rule; the codes are the stable field error codes of the API.</summary>
public enum WorkspaceFieldProblem
{
    None,
    Required,
    TooLong,
    Invalid,
}

/// <summary>
/// The W01 workspace creation rules (FR-002; owner decisions D-4/D-5): the name, the TR/EN locale, the billing country, the
/// IANA time zone and the server-derived currency preview. The country and time-zone lists are pinned reference data
/// (tzdata 2026f) embedded in this assembly; nothing is looked up on the host, so validation is the same everywhere.
/// </summary>
public static class WorkspaceRules
{
    /// <summary>Maximum name length in Unicode code points (JSON Schema <c>maxLength</c> and PostgreSQL <c>varchar</c> count code points).</summary>
    public const int NameMaxCodePoints = 160;

    /// <summary>Data residency is undecided (D-01): the region is recorded as unassigned and is never a residency claim (D-4).</summary>
    public const string UnassignedRegion = "unassigned";

    public static IReadOnlySet<string> Locales { get; } = new HashSet<string>(StringComparer.Ordinal) { "tr", "en" };

    public static IReadOnlySet<string> Countries { get; } = Load("countries");

    public static IReadOnlySet<string> TimeZones { get; } = Load("time-zones");

    /// <summary>
    /// Checks a workspace name and returns its normalized form (NFC, trimmed). Lone surrogates, private-use and unassigned
    /// code points are rejected <b>before</b> normalization (normalizing invalid UTF-16 throws); control and format
    /// characters (except ZWJ/ZWNJ) and whitespace-only names are rejected after it.
    /// </summary>
    public static WorkspaceFieldProblem CheckName(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(raw))
        {
            return WorkspaceFieldProblem.Required;
        }

        for (var i = 0; i < raw.Length; i++)
        {
            if (char.IsSurrogate(raw[i]))
            {
                if (!char.IsSurrogatePair(raw, i))
                {
                    return WorkspaceFieldProblem.Invalid;
                }

                i++;
            }
        }

        foreach (var rune in raw.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate)
            {
                return WorkspaceFieldProblem.Invalid;
            }
        }

        var candidate = raw.Normalize(NormalizationForm.FormC).Trim();
        if (candidate.Length == 0)
        {
            return WorkspaceFieldProblem.Required;
        }

        var codePoints = 0;
        foreach (var rune in candidate.EnumerateRunes())
        {
            codePoints++;
            var category = Rune.GetUnicodeCategory(rune);
            var isJoiner = rune.Value is 0x200C or 0x200D;
            if (category is UnicodeCategory.Control || (category is UnicodeCategory.Format && !isJoiner)
                || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return WorkspaceFieldProblem.Invalid;
            }
        }

        if (codePoints > NameMaxCodePoints)
        {
            return WorkspaceFieldProblem.TooLong;
        }

        if (candidate.EnumerateRunes().All(static r => Rune.IsWhiteSpace(r) || r.Value is 0x200C or 0x200D))
        {
            return WorkspaceFieldProblem.Required;
        }

        normalized = candidate;
        return WorkspaceFieldProblem.None;
    }

    public static bool IsLocale(string? value) => value is not null && Locales.Contains(value);

    /// <summary>An officially assigned ISO 3166-1 alpha-2 code, upper case exactly. Never derived from language or IP.</summary>
    public static bool IsCountry(string? value) => value is { Length: 2 } && Countries.Contains(value);

    /// <summary>A pinned IANA time-zone id (zone.tab locations plus Etc/UTC), exact spelling.</summary>
    public static bool IsTimeZone(string? value) => value is { Length: > 0 and <= 80 } && TimeZones.Contains(value);

    /// <summary>
    /// The currency preview (ADR-011; D-5): TRY for Turkey, USD for every other accepted country. A preview only: not a
    /// price, not verified billing eligibility, provider support or tax status; the country stays unverified.
    /// </summary>
    public static string CurrencyFor(string country) =>
        IsCountry(country)
            ? country == "TR" ? "TRY" : "USD"
            : throw new ArgumentException("An accepted billing country is required.", nameof(country));

    private static HashSet<string> Load(string name)
    {
        using var stream = typeof(WorkspaceRules).Assembly.GetManifestResourceStream($"DocRelay.Workspaces.Domain.ReferenceData.{name}.txt")
            ?? throw new InvalidOperationException($"Reference data {name} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var values = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#')
            {
                values.Add(line.Trim());
            }
        }

        return values.Count > 0 ? values : throw new InvalidOperationException($"Reference data {name} is empty.");
    }

}
