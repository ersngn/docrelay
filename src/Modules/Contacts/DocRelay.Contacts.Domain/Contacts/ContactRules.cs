using System.Globalization;
using System.Net.Mail;
using System.Text;

namespace DocRelay.Contacts.Domain.Contacts;

/// <summary>The outcome of one field rule; the request layer maps it to a stable field error code.</summary>
public enum ContactFieldProblem
{
    None,
    Required,
    TooLong,
    Invalid,
}

/// <summary>A validated email: the trimmed value kept for display and delivery, and its duplicate-policy key.</summary>
public readonly record struct EmailAddress(string Value, string Normalized)
{
    public override string ToString() => $"{nameof(EmailAddress)} {{ redacted }}";
}

/// <summary>
/// C01 field rules (criterion 1; owner decisions D01 and D14, design §3 and §5.1). Every length is counted in Unicode code
/// points, the unit PostgreSQL <c>varchar(n)</c> and JSON Schema use; never in UTF-16 units.
/// </summary>
public static class ContactRules
{
    public const string Person = "person";
    public const string Organization = "organization";

    public const int DisplayNameMaxCodePoints = 160;
    public const int EmailMinLength = 3;
    public const int EmailMaxLength = 254;
    public const int ExternalRefMaxCodePoints = 120;

    private static readonly HashSet<string> Locales = new(StringComparer.Ordinal) { "tr", "en" };

    public static bool IsType(string? value) => value is Person or Organization;

    public static bool IsLocale(string? value) => value is not null && Locales.Contains(value);

    /// <summary>
    /// The W01 name rules (WorkspaceRules.CheckName), repeated here because modules do not share domain code: invalid
    /// UTF-16, unassigned, private-use and surrogate code points are rejected before NFC normalization (normalizing
    /// invalid UTF-16 throws); control, format (except ZWJ/ZWNJ) and line or paragraph separators after it; then the value
    /// is trimmed, must not be blank and may hold at most <see cref="DisplayNameMaxCodePoints"/> code points.
    /// </summary>
    public static ContactFieldProblem CheckDisplayName(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(raw))
        {
            return ContactFieldProblem.Required;
        }

        if (HasInvalidCodePoints(raw))
        {
            return ContactFieldProblem.Invalid;
        }

        var candidate = raw.Normalize(NormalizationForm.FormC).Trim();
        if (candidate.Length == 0)
        {
            return ContactFieldProblem.Required;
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
                return ContactFieldProblem.Invalid;
            }
        }

        if (codePoints > DisplayNameMaxCodePoints)
        {
            return ContactFieldProblem.TooLong;
        }

        if (candidate.EnumerateRunes().All(static r => Rune.IsWhiteSpace(r) || r.Value is 0x200C or 0x200D))
        {
            return ContactFieldProblem.Required;
        }

        normalized = candidate;
        return ContactFieldProblem.None;
    }

    /// <summary>
    /// D01: trimmed; printable ASCII only (no whitespace or control characters, punycode domains); 3–254 characters; one
    /// plain address with exactly one '@' and no display name (the Identity policy). The normalized key is the invariant
    /// ASCII lowercase. No Turkish folding and no provider rules: case-insensitive local parts are a DocRelay duplicate
    /// policy, not an email protocol rule.
    /// </summary>
    public static ContactFieldProblem CheckEmail(string? raw, out EmailAddress address)
    {
        address = default;
        var value = raw?.Trim(' ', '\t', '\r', '\n') ?? "";
        if (value.Length == 0)
        {
            return ContactFieldProblem.Required;
        }

        if (value.Length > EmailMaxLength)
        {
            return ContactFieldProblem.TooLong;
        }

        if (value.Length < EmailMinLength
            || value.Any(static c => c is < (char)0x21 or > (char)0x7E)
            || value.Count(static c => c == '@') != 1
            || !MailAddress.TryCreate(value, out var parsed)
            || !string.Equals(parsed.Address, value, StringComparison.Ordinal)
            || parsed.DisplayName.Length != 0)
        {
            return ContactFieldProblem.Invalid;
        }

        address = new EmailAddress(value, AsciiLower(value));
        return ContactFieldProblem.None;
    }

    /// <summary>
    /// Trimmed, not blank, at most <see cref="ExternalRefMaxCodePoints"/> code points, valid UTF-16, and no control or format
    /// character. Control (Cc): C0/C1, NUL included; PostgreSQL rejects NUL, which would otherwise be a 500 (security review
    /// M-1). Format (Cf): bidi embeddings, overrides and isolates, zero-width space and joiners, BOM, soft hyphen and tags
    /// (owner decision A, 2026-12-10, tightening D14). Prohibited characters are rejected, never removed.
    /// </summary>
    public static ContactFieldProblem CheckExternalRef(string raw, out string normalized)
    {
        ArgumentNullException.ThrowIfNull(raw);
        normalized = "";
        if (HasInvalidCodePoints(raw) || HasControlOrFormat(raw))
        {
            return ContactFieldProblem.Invalid;
        }

        var candidate = raw.Trim();
        if (candidate.Length == 0)
        {
            return ContactFieldProblem.Required;
        }

        if (candidate.EnumerateRunes().Count() > ExternalRefMaxCodePoints)
        {
            return ContactFieldProblem.TooLong;
        }

        normalized = candidate;
        return ContactFieldProblem.None;
    }

    /// <summary>
    /// Lowercase of ASCII letters only (culture-independent; equal to PostgreSQL <c>lower(x COLLATE "C")</c> on ASCII).
    /// </summary>
    public static string AsciiLower(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return string.Create(value.Length, value, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    /// <summary>True when the value holds a C0 or C1 control character (Unicode category Cc), NUL included.</summary>
    public static bool HasControl(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Any(char.IsControl);
    }

    /// <summary>True when the value holds a control (Cc) or format (Cf) code point. Call only on valid UTF-16.</summary>
    private static bool HasControlOrFormat(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasInvalidCodePoints(string raw)
    {
        for (var i = 0; i < raw.Length; i++)
        {
            if (char.IsSurrogate(raw[i]))
            {
                if (!char.IsSurrogatePair(raw, i))
                {
                    return true;
                }

                i++;
            }
        }

        foreach (var rune in raw.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate)
            {
                return true;
            }
        }

        return false;
    }
}
