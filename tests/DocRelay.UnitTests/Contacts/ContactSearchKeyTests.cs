using System.Globalization;
using System.Text;
using DocRelay.Contacts.Domain.Contacts;

namespace DocRelay.UnitTests.Contacts;

/// <summary>D07 (S2 search key) and I-7 (the 480-code-point bound; design §3, §6).</summary>
public sealed class ContactSearchKeyTests
{
    [Theory]
    [InlineData("cagri", "Çağrı")]
    [InlineData("gokce", "Gökçe")]
    [InlineData("isil", "Işıl")]
    [InlineData("ibrahim", "İbrahim")]
    [InlineData("yilmaz", "Yılmaz")]
    [InlineData("ozgur", "Özgür")]
    public void DOM_04_turkish_names_fold_to_their_ascii_search_form(string typed, string stored) =>
        Assert.Contains(ContactSearchKey.Fold(typed), ContactSearchKey.Fold(stored), StringComparison.Ordinal);

    [Theory]
    [InlineData("I")]
    [InlineData("İ")]
    [InlineData("i")]
    [InlineData("ı")]
    public void DOM_04_every_turkish_i_folds_to_ascii_i(string value) => Assert.Equal("i", ContactSearchKey.Fold(value));

    [Fact]
    public void DOM_04_composed_and_decomposed_forms_fold_alike()
    {
        Assert.Equal(ContactSearchKey.Fold("Çağrı"), ContactSearchKey.Fold("Çağrı"));
        Assert.Equal("cagri", ContactSearchKey.Fold("Çağrı"));
        Assert.Equal(ContactSearchKey.Fold("Café"), ContactSearchKey.Fold("Café"));
        Assert.Equal("ozgur", ContactSearchKey.Fold("Özgür"));
    }

    [Theory]
    [InlineData("  Ayşe   Yılmaz  ", "ayse yilmaz")]
    [InlineData("Ayşe\tYılmaz", "ayse yilmaz")]
    [InlineData("Müller", "muller")] // documented limitation: ü → u, never ue
    public void DOM_04_whitespace_collapses_and_marks_drop(string value, string expected) =>
        Assert.Equal(expected, ContactSearchKey.Fold(value));

    [Fact]
    public void Folding_is_culture_independent()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal("istanbul", ContactSearchKey.Fold("ISTANBUL"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>
    /// DOM-05 (I-7, architect m-10): every code point a valid display name may contain expands to at most
    /// <see cref="ContactSearchKey.MaxExpansion"/> code points, so a valid 160-code-point name folds within
    /// <see cref="ContactSearchKey.MaxLength"/> code points. Exhaustive over all Unicode scalar values, astral included.
    /// </summary>
    [Fact]
    public void DOM_05_no_allowed_code_point_expands_beyond_the_bound()
    {
        var worst = 0;
        var worstValue = 0;
        for (var value = 0; value <= 0x10FFFF; value++)
        {
            if (value is >= 0xD800 and <= 0xDFFF)
            {
                continue;
            }

            var text = char.ConvertFromUtf32(value);
            if (ContactRules.CheckDisplayName("a" + text, out var normalized) != ContactFieldProblem.None)
            {
                continue; // not allowed in a display name
            }

            var folded = ContactSearchKey.Fold(normalized[1..].Length == 0 ? text : normalized[1..]);
            var length = folded.EnumerateRunes().Count();
            if (length > worst)
            {
                worst = length;
                worstValue = value;
            }
        }

        Assert.True(worst <= ContactSearchKey.MaxExpansion, $"U+{worstValue:X4} folds to {worst} code points");
        Assert.Equal(480, ContactRules.DisplayNameMaxCodePoints * ContactSearchKey.MaxExpansion);
        Assert.Equal(ContactSearchKey.MaxLength, ContactRules.DisplayNameMaxCodePoints * ContactSearchKey.MaxExpansion);
    }

    [Fact]
    public void DOM_05_the_hangul_worst_case_fills_the_column_exactly_and_still_fits()
    {
        var name = new string('퓛', 160); // a Hangul syllable with a final consonant: three jamo under NFD
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckDisplayName(name, out var normalized));
        var folded = ContactSearchKey.Fold(normalized);
        Assert.Equal(480, folded.EnumerateRunes().Count());
        Assert.True(ContactSearchKey.FitsColumn(folded));
    }

    [Fact]
    public void The_column_bound_counts_code_points_not_utf16_units()
    {
        var astral = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1D11E), 480)); // 960 UTF-16 units
        Assert.True(ContactSearchKey.FitsColumn(astral));
        Assert.False(ContactSearchKey.FitsColumn(astral + "a"));
    }

    [Fact]
    public void An_empty_or_mark_only_term_folds_to_empty()
    {
        Assert.Equal("", ContactSearchKey.Fold("   "));
        Assert.Equal("", ContactSearchKey.Fold("́̈"));
        Assert.Equal("", ContactSearchKey.Fold(new StringBuilder().Append('̀', 5).ToString()));
    }
}
