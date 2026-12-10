using System.Globalization;
using System.Text;
using DocRelay.Contacts.Domain.Contacts;

namespace DocRelay.UnitTests.Contacts;

/// <summary>C01 field rules (criterion 1; owner decisions D01, D14; design §5.1): type, name, email, locale, external reference.</summary>
public sealed class ContactRulesTests
{
    [Theory]
    [InlineData("person", true)]
    [InlineData("organization", true)]
    [InlineData("Person", false)]
    [InlineData("company", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void DOM_01_only_the_two_wire_types_are_valid(string? type, bool valid) =>
        Assert.Equal(valid, ContactRules.IsType(type));

    [Theory]
    [InlineData("tr", true)]
    [InlineData("en", true)]
    [InlineData("TR", false)]
    [InlineData("de", false)]
    [InlineData(null, false)]
    public void Locale_is_tr_or_en_exactly(string? locale, bool valid) => Assert.Equal(valid, ContactRules.IsLocale(locale));

    [Theory]
    [InlineData("Ayşe Yılmaz", ContactFieldProblem.None, "Ayşe Yılmaz")]
    [InlineData("  Çağrı Ünlü  ", ContactFieldProblem.None, "Çağrı Ünlü")]
    [InlineData("Café", ContactFieldProblem.None, "Café")]
    [InlineData(null, ContactFieldProblem.Required, "")]
    [InlineData("   ", ContactFieldProblem.Required, "")]
    [InlineData("\u00a0", ContactFieldProblem.Required, "")]
    [InlineData("a\u0000b", ContactFieldProblem.Invalid, "")]
    [InlineData("a\u202eb", ContactFieldProblem.Invalid, "")]
    [InlineData("a\ue000b", ContactFieldProblem.Invalid, "")]
    [InlineData("a\u2028b", ContactFieldProblem.Invalid, "")]
    public void Display_names_follow_the_W01_name_rules(string? raw, ContactFieldProblem expected, string normalized)
    {
        Assert.Equal(expected, ContactRules.CheckDisplayName(raw, out var actual));
        Assert.Equal(normalized, actual);
    }

    /// <summary>DOM-02: the limit is 160 code points after NFC, never UTF-16 units (astral characters count once).</summary>
    [Fact]
    public void DOM_02_the_name_limit_counts_code_points_after_normalization()
    {
        var astral = char.ConvertFromUtf32(0x1D11E); // musical symbol G clef: two UTF-16 units, one code point
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckDisplayName(string.Concat(Enumerable.Repeat(astral, 160)), out _));
        Assert.Equal(ContactFieldProblem.TooLong, ContactRules.CheckDisplayName(string.Concat(Enumerable.Repeat(astral, 161)), out _));
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckDisplayName(new string('a', 160), out _));
        Assert.Equal(ContactFieldProblem.TooLong, ContactRules.CheckDisplayName(new string('a', 161), out _));
        // 160 base letters each followed by a combining acute compose to 160 code points under NFC.
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckDisplayName(string.Concat(Enumerable.Repeat("é", 160)), out var composed));
        Assert.Equal(160, composed.EnumerateRunes().Count());
    }

    [Fact]
    public void A_lone_surrogate_is_invalid_and_never_an_exception()
    {
        var lone = "a" + new string((char)0xD800, 1) + "b";
        Assert.Equal(ContactFieldProblem.Invalid, ContactRules.CheckDisplayName(lone, out _));
        Assert.Equal(ContactFieldProblem.Invalid, ContactRules.CheckExternalRef(lone, out _));
    }

    [Theory]
    [InlineData("a@example.test", "a@example.test", "a@example.test")]
    [InlineData("  Ayse.Yilmaz@Example.TEST ", "Ayse.Yilmaz@Example.TEST", "ayse.yilmaz@example.test")]
    [InlineData("I@X.TEST", "I@X.TEST", "i@x.test")]
    [InlineData("first.last+tag@example.test", "first.last+tag@example.test", "first.last+tag@example.test")]
    [InlineData("user@xn--bcher-kva.example", "user@xn--bcher-kva.example", "user@xn--bcher-kva.example")]
    public void DOM_03_emails_are_trimmed_kept_and_normalized_to_ascii_lowercase(string raw, string email, string normalized)
    {
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckEmail(raw, out var address));
        Assert.Equal(email, address.Value);
        Assert.Equal(normalized, address.Normalized);
    }

    [Theory]
    [InlineData(null, ContactFieldProblem.Required)]
    [InlineData("", ContactFieldProblem.Required)]
    [InlineData("   ", ContactFieldProblem.Required)]
    [InlineData("a@", ContactFieldProblem.Invalid)]
    [InlineData("@b", ContactFieldProblem.Invalid)]
    [InlineData("a b@example.test", ContactFieldProblem.Invalid)]
    [InlineData("a@@example.test", ContactFieldProblem.Invalid)]
    [InlineData("ayşe@example.test", ContactFieldProblem.Invalid)] // non-ASCII local part
    [InlineData("a@bücher.example", ContactFieldProblem.Invalid)] // Unicode domain: punycode only
    [InlineData("a\u0007@example.test", ContactFieldProblem.Invalid)] // control character
    [InlineData("Ayşe <a@example.test>", ContactFieldProblem.Invalid)] // display-name form
    [InlineData("ı@example.test", ContactFieldProblem.Invalid)]
    public void DOM_03_invalid_emails_are_rejected(string? raw, ContactFieldProblem expected) =>
        Assert.Equal(expected, ContactRules.CheckEmail(raw, out _));

    [Fact]
    public void DOM_02_the_email_limit_is_254_after_trimming()
    {
        var at254 = new string('a', 64) + "@" + new string('b', 61) + "." + new string('b', 61) + "." + new string('b', 60) + ".test";
        Assert.Equal(254, at254.Length);
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckEmail("  " + at254 + "  ", out _));
        Assert.Equal(ContactFieldProblem.TooLong, ContactRules.CheckEmail(at254 + "x", out _));
    }

    /// <summary>DOM-03 negative control: a culture-sensitive lowercase would give a dotless ı under tr-TR.</summary>
    [Fact]
    public void DOM_03_normalization_ignores_the_current_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(ContactFieldProblem.None, ContactRules.CheckEmail("IIII@EXAMPLE.TEST", out var address));
            Assert.Equal("iiii@example.test", address.Normalized);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("CRM-42", ContactFieldProblem.None, "CRM-42")]
    [InlineData("  CRM-42 ", ContactFieldProblem.None, "CRM-42")]
    [InlineData("", ContactFieldProblem.Required, "")]
    [InlineData("   ", ContactFieldProblem.Required, "")]
    public void External_references_are_trimmed_and_never_blank(string raw, ContactFieldProblem expected, string normalized)
    {
        Assert.Equal(expected, ContactRules.CheckExternalRef(raw, out var actual));
        Assert.Equal(normalized, actual);
    }

    [Fact]
    public void DOM_02_the_external_reference_limit_is_120_code_points_after_trimming()
    {
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckExternalRef(" " + new string('x', 120) + " ", out _));
        Assert.Equal(ContactFieldProblem.TooLong, ContactRules.CheckExternalRef(new string('x', 121), out _));
        var astral = char.ConvertFromUtf32(0x1F600);
        Assert.Equal(ContactFieldProblem.None, ContactRules.CheckExternalRef(string.Concat(Enumerable.Repeat(astral, 120)), out _));
    }

    [Fact]
    public void Email_normalization_is_plain_ascii_lowercase()
    {
        var builder = new StringBuilder();
        for (var c = (char)0x21; c <= 0x7E; c++)
        {
            builder.Append(c);
        }

        var all = builder.ToString();
        Assert.Equal(all.ToLowerInvariant(), ContactRules.AsciiLower(all));
    }
}
