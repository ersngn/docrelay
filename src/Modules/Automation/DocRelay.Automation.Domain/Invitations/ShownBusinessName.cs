using System.Globalization;
using System.Text;

namespace DocRelay.Automation.Domain.Invitations;

/// <summary>
/// The form in which an email shows a business name (N01 design §4.8). Anyone who signs up chooses that name, and it opens the subject and
/// the first line of an email from DocRelay's domain, so it must not carry a link, an address or a telephone number that a mail client or a
/// reader would follow. Each character is judged by its compatibility form (NFKC), so a full-width or small variant counts like the plain one.
/// <para>What stays possible: any other text of up to <see cref="MaxCodePoints"/> characters, look-alike names and short service numbers
/// (owner decision OD-N01-7).</para>
/// </summary>
public static class ShownBusinessName
{
    public const int MaxCodePoints = 80;

    /// <summary>A run of this many digits or more is taken for a telephone number.</summary>
    public const int TelephoneDigits = 9;

    /// <summary>The name to show, or null when nothing of it can be shown; the caller then uses a neutral phrase.</summary>
    public static string? From(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var shown = Cut(Join(WithoutTelephoneNumbers(name.EnumerateRunes().Where(static r => !IsInvisible(r)).Select(Mark.Of).ToList())));
        return shown.Length > 0 && IsHarmless(shown) ? shown : null;
    }

    /// <summary>The testable result: no separator of an address or link is left, and every dot is followed by white space or ends the name.</summary>
    public static bool IsHarmless(string shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        var marks = shown.EnumerateRunes().Select(Mark.Of).ToList();
        return !marks.Where((mark, i) => mark.IsSeparator || (mark.IsDot && i + 1 < marks.Count && !marks[i + 1].IsSpace)).Any();
    }

    /// <summary>One visible character and what its compatibility form says about it.</summary>
    private sealed record Mark(string Text, string Form)
    {
        public static readonly Mark Space = new(" ", " ");

        public bool IsSpace { get; } = Text.EnumerateRunes().All(Rune.IsWhiteSpace);

        public bool IsSeparator { get; } = Form.AsSpan().ContainsAny(@"/\@:");

        public bool IsDot { get; } = Form.AsSpan().ContainsAny(".\u3002");

        public int Digits { get; } = Form.EnumerateRunes().Count(static r => Rune.GetUnicodeCategory(r) == UnicodeCategory.DecimalDigitNumber);

        /// <summary>What may stand between the digits of a telephone number.</summary>
        public bool IsFiller => IsSpace || Form.EnumerateRunes().All(static r => r.Value is '.' or '+' or 0x3002 or 0x2212
            || Rune.GetUnicodeCategory(r) is UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation);

        public static Mark Of(Rune rune)
        {
            var text = rune.ToString();
            return new Mark(text, text.Normalize(NormalizationForm.FormKC));
        }

        public override string ToString() => $"{nameof(Mark)} {{ redacted }}";
    }

    /// <summary>Characters without a look of their own: they could hide what stands around them from these rules.</summary>
    private static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
        || rune.Value is 0x034F // combining grapheme joiner
            or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF) or (>= 0x180B and <= 0x180F) // variation selectors
            or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x17B4 or 0x17B5 or 0x2800; // Hangul fillers, Khmer inherent vowels, the blank Braille pattern

    /// <summary>Separators become spaces; then every run of <see cref="TelephoneDigits"/> digits or more, first digit to last, becomes one.</summary>
    private static List<Mark> WithoutTelephoneNumbers(List<Mark> marks)
    {
        var kept = new List<Mark>(marks.Count);
        var (start, end, digits) = (-1, -1, 0); // the current run, as positions in kept
        foreach (var mark in marks.Select(static m => m.IsSeparator ? Mark.Space : m).Append(null))
        {
            if (mark is null || (mark.Digits == 0 && !mark.IsFiller))
            {
                if (digits >= TelephoneDigits)
                {
                    kept.RemoveRange(start, end - start + 1);
                    kept.Insert(start, Mark.Space);
                }

                (start, end, digits) = (-1, -1, 0);
            }

            if (mark is null)
            {
                break;
            }

            if (mark.Digits > 0)
            {
                (start, end, digits) = (start < 0 ? kept.Count : start, kept.Count, digits + mark.Digits);
            }

            kept.Add(mark);
        }

        return kept;
    }

    /// <summary>One space for any white space, and one after every dot; none at the ends.</summary>
    private static string Join(List<Mark> marks)
    {
        var text = new StringBuilder();
        var space = false;
        foreach (var mark in marks)
        {
            if (mark.IsSpace)
            {
                space = true;
                continue;
            }

            if (space && text.Length > 0)
            {
                text.Append(' ');
            }

            text.Append(mark.Text);
            space = mark.IsDot;
        }

        return text.ToString();
    }

    /// <summary>At most <see cref="MaxCodePoints"/> code points, never inside a grapheme.</summary>
    private static string Cut(string text)
    {
        var (length, codePoints) = (0, 0);
        while (length < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text.AsSpan(length));
            var added = 0;
            foreach (var _ in text.AsSpan(length, next).EnumerateRunes())
            {
                added++;
            }

            if (codePoints + added > MaxCodePoints)
            {
                break;
            }

            (length, codePoints) = (length + next, codePoints + added);
        }

        return text[..length].TrimEnd();
    }
}
