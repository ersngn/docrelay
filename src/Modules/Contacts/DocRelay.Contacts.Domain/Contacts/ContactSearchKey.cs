using System.Globalization;
using System.Text;

namespace DocRelay.Contacts.Domain.Contacts;

/// <summary>
/// The S2 display-name search key (owner decision D07, invariant I-7): canonical decomposition (NFD), non-spacing marks
/// dropped, dotless ı mapped to i, invariant lowercase per code point, whitespace collapsed to one space and trimmed. The
/// same function folds stored names and search terms, so "cagri" finds "Çağrı". It never folds emails (D01) and its result is
/// never exposed: not in responses, logs, traces or cursors.
/// <para>Limitation: German ü folds to u, not ue. The result depends on the runtime's Unicode data, so a .NET Unicode-version
/// upgrade requires recomputing the stored keys (design §8).</para>
/// </summary>
public static class ContactSearchKey
{
    /// <summary>The proven per-code-point worst case of a valid display name (Hangul syllables: three jamo).</summary>
    public const int MaxExpansion = 3;

    /// <summary>The <c>search_key</c> column bound in code points: 160 × <see cref="MaxExpansion"/>.</summary>
    public const int MaxLength = ContactRules.DisplayNameMaxCodePoints * MaxExpansion;

    private const int DotlessI = 0x0131;

    public static string Fold(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var pendingSpace = false;
        foreach (var rune in decomposed.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            var mapped = rune.Value == DotlessI ? new Rune('i') : Rune.ToLowerInvariant(rune);
            builder.Append(mapped.ToString());
        }

        return builder.ToString();
    }

    /// <summary>True when <paramref name="folded"/> fits the <c>varchar(480)</c> column (code points, not UTF-16 units).</summary>
    public static bool FitsColumn(string folded)
    {
        ArgumentNullException.ThrowIfNull(folded);
        return folded.EnumerateRunes().Count() <= MaxLength;
    }
}
