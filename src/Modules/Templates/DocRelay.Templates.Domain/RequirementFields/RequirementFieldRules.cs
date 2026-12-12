using System.Globalization;
using System.Text;

namespace DocRelay.Templates.Domain.RequirementFields;

/// <summary>A rule violation, mapped to the six field error codes by the codec (ADR-014 §2).</summary>
public enum FieldViolation
{
    None,
    Required,
    TooShort,
    TooLong,
    OutOfRange,
    InvalidFormat,
    Invalid,
}

/// <summary>The text members of a field configuration (ADR-020 C-6 table).</summary>
public enum TextMember
{
    FieldKey,
    Label,
    HelpText,
    OptionLabel,
    OptionValue,
}

/// <summary>A number token decided on its text (ADR-020 C-1/C-2). <see cref="Canonical"/> is the plain decimal form.</summary>
public readonly record struct NumberToken(bool IsWellFormed, bool IsNegative, string Digits, long Exponent)
{
    /// <summary>Digits after normalization from the first non-zero digit to the last kept digit (0 for zero).</summary>
    public long SignificantSpan => Digits.Length == 0 ? 0 : Digits.Length + Math.Max(Exponent, 0);

    public long FractionDigits => Exponent < 0 ? -Exponent : 0;

    public long IntegerDigits => Digits.Length == 0 ? 0 : Math.Max(Digits.Length + Exponent, 0);

    public bool IsZero => Digits.Length == 0;

    public string Canonical
    {
        get
        {
            if (IsZero)
            {
                return "0";
            }

            string body;
            if (Exponent >= 0)
            {
                body = Digits + new string('0', (int)Exponent);
            }
            else
            {
                var fraction = (int)-Exponent;
                body = fraction >= Digits.Length
                    ? "0." + new string('0', fraction - Digits.Length) + Digits
                    : Digits[..^fraction] + "." + Digits[^fraction..];
            }

            return IsNegative ? "-" + body : body;
        }
    }

    public override string ToString() => "NumberToken";
}

/// <summary>
/// The authoritative requirement-field rules (T01, ADR-020). Pure functions over primitive values; no framework, no
/// I/O. Called only by the codec in DocRelay.Templates.Infrastructure (I-12b).
/// </summary>
public static class RequirementFieldRules
{
    public const int MaxFields = 100;
    public const int MaxOptions = 100;
    public const int MaxMime = 6;
    public const int MaxEnvelopeDigits = 15;
    public const int MaxFractionDigits = 6;
    public const int MaxScale = 6;

    public static readonly IReadOnlyList<string> AllowedMimeValues =
    [
        "application/pdf", "image/jpeg", "image/png",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "text/csv",
    ];

    /// <summary>The explicit Unicode White_Space set W (ADR-020 C-6); no platform <c>Trim</c>.</summary>
    public static bool IsW(int codePoint) => codePoint is >= 0x09 and <= 0x0D or 0x20 or 0x85 or 0xA0 or 0x1680
        or >= 0x2000 and <= 0x200A or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000;

    private static bool IsControl(int c) => c is <= 0x1F or >= 0x7F and <= 0x9F;

    public static (int Min, int Max) Limits(TextMember member) => member switch
    {
        TextMember.FieldKey => (1, 80),
        TextMember.Label => (1, 160),
        TextMember.HelpText => (0, 2000),
        TextMember.OptionLabel => (1, 160),
        TextMember.OptionValue => (1, 80),
        _ => throw new ArgumentOutOfRangeException(nameof(member)),
    };

    public static int CodePoints(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// ADR-020 C-6 steps 2–5 for one decoded string (valid UTF-16; unpaired surrogates were rejected while decoding).
    /// Returns the first violation and, when none, the canonical text.
    /// </summary>
    public static FieldViolation CheckText(TextMember member, string received, out string canonical)
    {
        ArgumentNullException.ThrowIfNull(received);
        canonical = "";
        var (min, max) = Limits(member);

        // Step 2: NUL.
        if (received.Contains('\0', StringComparison.Ordinal))
        {
            return FieldViolation.Invalid; // C-6 step 2: NUL is INVALID for every member
        }

        // Step 3: received length in code points.
        var receivedLength = CodePoints(received);
        if (receivedLength == 0 && min >= 1)
        {
            return FieldViolation.Required;
        }

        if (receivedLength > max)
        {
            return FieldViolation.TooLong;
        }

        // Step 4: the member's permitted normalization only.
        var text = member switch
        {
            TextMember.HelpText => Nfc(TrimW(received.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))),
            TextMember.Label or TextMember.OptionLabel => Nfc(TrimW(received)),
            _ => received,
        };

        // Step 5 (owner order): canonical length, then required (minimum 1 only), then member rules.
        if (CodePoints(text) > max)
        {
            return FieldViolation.TooLong;
        }

        if (min >= 1 && (text.Length == 0 || AllW(text)))
        {
            return FieldViolation.Required;
        }

        switch (member)
        {
            case TextMember.FieldKey:
                if (!IsFieldKey(text))
                {
                    return FieldViolation.InvalidFormat;
                }

                break;
            case TextMember.OptionValue:
                if (IsW(FirstRune(text)) || IsW(LastRune(text)))
                {
                    return FieldViolation.InvalidFormat;
                }

                if (HasRune(text, static c => IsControl(c)))
                {
                    return FieldViolation.Invalid;
                }

                break;
            case TextMember.Label or TextMember.OptionLabel:
                if (HasRune(text, static c => IsControl(c) || c is 0x2028 or 0x2029))
                {
                    return FieldViolation.Invalid;
                }

                break;
            case TextMember.HelpText:
                if (HasRune(text, static c => IsControl(c) && c is not ('\n' or '\t')))
                {
                    return FieldViolation.Invalid;
                }

                break;
        }

        canonical = text;
        return FieldViolation.None;
    }

    /// <summary><c>^[a-z][a-z0-9_]*$</c> as a full-string, ordinal match (no trailing-LF tolerance).</summary>
    public static bool IsFieldKey(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text[0] is < 'a' or > 'z')
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Removes leading and trailing W code points (ADR-020 C-6). Valid UTF-16 is scanned in place: the same instance is
    /// returned when nothing is trimmed, otherwise one substring (T01-T03 Stage A O-1). Text with an unpaired surrogate
    /// keeps the original rune-rebuild path, which replaces each unpaired surrogate by U+FFFD (the codec never passes such
    /// text: it is rejected while decoding).
    /// </summary>
    public static string TrimW(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (HasUnpairedSurrogate(text))
        {
            return TrimWRebuildingRunes(text);
        }

        var span = text.AsSpan();
        var start = 0;
        while (start < span.Length)
        {
            Rune.DecodeFromUtf16(span[start..], out var rune, out var length);
            if (!IsW(rune.Value))
            {
                break;
            }

            start += length;
        }

        var end = span.Length;
        while (end > start)
        {
            Rune.DecodeLastFromUtf16(span[start..end], out var rune, out var length);
            if (!IsW(rune.Value))
            {
                break;
            }

            end -= length;
        }

        return start == 0 && end == span.Length ? text : text[start..end];
    }

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }

            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }

                i++;
            }
        }

        return false;
    }

    /// <summary>The original rune-rebuild trim, kept for text with an unpaired surrogate (each one becomes U+FFFD).</summary>
    private static string TrimWRebuildingRunes(string text)
    {
        var runes = text.EnumerateRunes().ToList();
        var start = 0;
        var end = runes.Count;
        while (start < end && IsW(runes[start].Value))
        {
            start++;
        }

        while (end > start && IsW(runes[end - 1].Value))
        {
            end--;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = start; i < end; i++)
        {
            builder.Append(runes[i].ToString());
        }

        return builder.ToString();
    }

    private static string Nfc(string text) => text.Normalize(NormalizationForm.FormC);

    // T01-T03 Stage A O-2: plain loops over the rune enumerator (a struct): no LINQ, no boxing, no capturing closure.
    private static bool AllW(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (!IsW(rune.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static int FirstRune(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            return rune.Value;
        }

        throw new InvalidOperationException("The text is empty.");
    }

    private static int LastRune(string text)
    {
        var last = -1;
        foreach (var rune in text.EnumerateRunes())
        {
            last = rune.Value;
        }

        return last >= 0 ? last : throw new InvalidOperationException("The text is empty.");
    }

    private static bool HasRune(string text, Func<int, bool> predicate)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (predicate(rune.Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads a JSON number token (already grammar-valid) into sign, significant digits and power of ten, without
    /// expanding the exponent (ADR-020 C-1 step 1).
    /// </summary>
    public static NumberToken ReadNumber(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var i = 0;
        var negative = false;
        if (i < token.Length && token[i] == '-')
        {
            negative = true;
            i++;
        }

        var integer = new StringBuilder();
        while (i < token.Length && char.IsAsciiDigit(token[i]))
        {
            integer.Append(token[i++]);
        }

        var fraction = new StringBuilder();
        if (i < token.Length && token[i] == '.')
        {
            i++;
            while (i < token.Length && char.IsAsciiDigit(token[i]))
            {
                fraction.Append(token[i++]);
            }
        }

        long exponent = 0;
        if (i < token.Length && token[i] is 'e' or 'E')
        {
            i++;
            var expNegative = false;
            if (i < token.Length && token[i] is '+' or '-')
            {
                expNegative = token[i] == '-';
                i++;
            }

            while (i < token.Length && char.IsAsciiDigit(token[i]))
            {
                // Saturate: any exponent beyond a billion is far outside every envelope (no expansion).
                exponent = Math.Min(exponent * 10 + (token[i++] - '0'), 1_000_000_000);
            }

            if (expNegative)
            {
                exponent = -exponent;
            }
        }

        if (integer.Length == 0 || i != token.Length)
        {
            return new NumberToken(false, false, "", 0);
        }

        var digits = (integer.ToString() + fraction).TrimStart('0');
        var power = exponent - fraction.Length;
        var trimmed = digits.TrimEnd('0');
        power += digits.Length - trimmed.Length;
        return trimmed.Length == 0
            ? new NumberToken(true, false, "", 0)
            : new NumberToken(true, negative, trimmed, power);
    }

    /// <summary>ADR-020 C-1 envelope: at most 6 fraction digits and a significant span of at most 15.</summary>
    public static bool WithinEnvelope(NumberToken token) =>
        token.IsWellFormed && token.FractionDigits <= MaxFractionDigits && token.SignificantSpan <= MaxEnvelopeDigits;

    /// <summary>ADR-020 C-2: an integral value within [min, max]; decided on the token, never expanded.</summary>
    public static FieldViolation CheckInteger(NumberToken token, long min, long max, out long value)
    {
        value = 0;
        if (!token.IsWellFormed || token.FractionDigits > 0)
        {
            return FieldViolation.Invalid;
        }

        if (token.IntegerDigits > 18)
        {
            return FieldViolation.OutOfRange;
        }

        value = long.Parse(token.Canonical, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return value < min || value > max ? FieldViolation.OutOfRange : FieldViolation.None;
    }

    /// <summary>ADR-020 C-3: strict YYYY-MM-DD, years 0001–9999, real calendar dates.</summary>
    public static bool TryReadDate(string text, out DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(text);
        date = default;
        if (text.Length != 10 || text[4] != '-' || text[7] != '-')
        {
            return false;
        }

        for (var i = 0; i < 10; i++)
        {
            if (i is not (4 or 7) && !char.IsAsciiDigit(text[i]))
            {
                return false;
            }
        }

        var year = int.Parse(text.AsSpan(0, 4), CultureInfo.InvariantCulture);
        var month = int.Parse(text.AsSpan(5, 2), CultureInfo.InvariantCulture);
        var day = int.Parse(text.AsSpan(8, 2), CultureInfo.InvariantCulture);
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        date = new DateOnly(year, month, day);
        return true;
    }

    /// <summary>ADR-020 C-1 relations: fraction digits ≤ scale; integer digits + scale ≤ 15 (each bound present).</summary>
    public static bool BoundFitsScale(NumberToken bound, int scale) =>
        bound.FractionDigits <= scale && bound.IntegerDigits + scale <= MaxEnvelopeDigits;

    /// <summary>Index of the first repeated value (the second occurrence), or -1 (ordinal comparison, ADR-020 C-8).</summary>
    public static int FirstDuplicate(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < values.Count; i++)
        {
            if (!seen.Add(values[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
