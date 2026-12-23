using System.Text;
using DocRelay.Automation.Domain.Invitations;

namespace DocRelay.UnitTests.Automation;

/// <summary>The business name as an email shows it (N01 design §4.8; matrix T25, S5).</summary>
public sealed class ShownBusinessNameTests
{
    [Theory]
    [InlineData("Acme", "Acme")]
    [InlineData("  Örnek   Yazılım\u00A0A.Ş.  ", "Örnek Yazılım A. Ş.")]
    [InlineData("Booking.com", "Booking. com")]
    [InlineData("Acme Ltd.", "Acme Ltd.")]
    [InlineData("שלום בע\"מ", "שלום בע\"מ")]           // right to left: kept as it is
    [InlineData("شركة المثال", "شركة المثال")]
    [InlineData("株式会社サンプル", "株式会社サンプル")]
    [InlineData("Smith & Sons <Ltd>", "Smith & Sons <Ltd>")] // encoding is the email's job
    public void An_ordinary_name_stays_readable(string name, string shown) => Assert.Equal(shown, ShownBusinessName.From(name));

    [Theory]
    [InlineData("https://evil.example/login?a=1", "https evil. example login?a=1")]
    [InlineData("www.evil.example", "www. evil. example")]
    [InlineData("pay@evil.example", "pay evil. example")]
    [InlineData("a\\b", "a b")]
    [InlineData("evil\u3002com", "evil\u3002 com")]        // ideographic full stop
    [InlineData("evil\uFF0Ecom", "evil\uFF0E com")]        // full-width full stop
    [InlineData("evil\uFF61com", "evil\uFF61 com")]        // half-width ideographic full stop
    [InlineData("evil\u2024com", "evil\u2024 com")]        // one dot leader
    [InlineData("evil\uFE52com", "evil\uFE52 com")]        // small full stop
    [InlineData("evil\u2026com", "evil\u2026 com")]        // ellipsis: three dots in one character
    [InlineData("https\uFF1A\uFF0F\uFF0Fevil", "https evil")] // full-width : and /
    [InlineData("a\uFE6Bb\uFE55c\uFE68d\uFF20e\uFF3Cf", "a b c d e f")] // small and full-width @ : \
    [InlineData("a\u2100b\u2105c", "a b c")]               // a/c and c/o in one character
    [InlineData("evil.\uFE0Fcom", "evil. com")]            // a variation selector after the dot
    [InlineData("evil.\u034Fcom", "evil. com")]            // a combining grapheme joiner after the dot
    [InlineData("evil.\u200Bcom", "evil. com")]            // a zero-width space is no white space
    [InlineData("evil.\u3164com", "evil. com")]            // a Hangul filler looks like nothing
    public void No_link_or_address_survives(string name, string shown)
    {
        Assert.Equal(shown, ShownBusinessName.From(name));
        Assert.True(ShownBusinessName.IsHarmless(shown));
        Assert.False(ShownBusinessName.IsHarmless(name)); // the entered name does not hold it, so the check is not vacuous
    }

    [Theory]
    [InlineData("Acme +90 532 123 45 67", "Acme +")]
    [InlineData("Acme (0212) 555-12-34 Destek", "Acme ( Destek")]
    [InlineData("0532/123/45/67 Acme", "Acme")]                       // separators become spaces first
    [InlineData("\uFF10\uFF15\uFF13\uFF12\uFF11\uFF12\uFF13\uFF14\uFF15 Acme", "Acme")] // full-width digits
    [InlineData("\u0660\u0661\u0662\u0663\u0664\u0665\u0666\u0667\u0668 Acme", "Acme")] // Arabic-Indic digits
    [InlineData("555\u3164123\u3164456", null)]
    [InlineData("555\u2800123\u2800456", null)] // the blank Braille pattern is a symbol by category, and looks like a space
    [InlineData("evil.(555123456)com", "evil. ( )com")]                // the run between a dot and letters does not join them
    [InlineData("Acme 444 1 234", "Acme 444 1 234")]                  // seven digits: a short service number
    [InlineData("Acme 12345678", "Acme 12345678")]
    [InlineData("Acme 123456789", "Acme")]
    [InlineData("Acme 2024 ve 2025", "Acme 2024 ve 2025")]             // letters end a run
    public void A_telephone_number_is_removed(string name, string? shown) => Assert.Equal(shown, ShownBusinessName.From(name));

    [Theory]
    [InlineData("Acme\r\nBcc: x", "AcmeBcc x")]
    [InlineData("Acme\u202Etxt", "Acmetxt")]        // right-to-left override
    [InlineData("Ac\u00ADme\u2028\u2029", "Acme")]  // soft hyphen, line and paragraph separators
    [InlineData("\U000E0041Acme", "Acme")]          // a tag character
    public void Invisible_and_control_characters_are_removed(string name, string shown) => Assert.Equal(shown, ShownBusinessName.From(name));

    [Theory]
    [InlineData("")]
    [InlineData(" \u00A0 ")]
    [InlineData("\u200B\u202E\uFE0F")]
    [InlineData("\u2800\u2800")]
    [InlineData("://@\\")]
    [InlineData("555 123 45 67 89")]
    public void Nothing_to_show_is_null(string name) => Assert.Null(ShownBusinessName.From(name));

    [Fact]
    public void A_long_name_is_cut_at_eighty_code_points_and_never_inside_a_grapheme()
    {
        Assert.Equal(new string('a', 80), ShownBusinessName.From(new string('a', 160)));
        Assert.Equal(new string('a', 79), ShownBusinessName.From(new string('a', 79) + "e\u0301"));                       // e with its accent does not fit
        Assert.Equal(new string('a', 78) + "e\u0301", ShownBusinessName.From(new string('a', 78) + "e\u0301" + "bbb"));
        Assert.Equal(80, ShownBusinessName.From(string.Concat(Enumerable.Repeat("\U0001D54F", 160)))!.EnumerateRunes().Count()); // astral characters count once
        Assert.Equal(new string('a', 79), ShownBusinessName.From(new string('a', 79) + " bbb"));                          // no space at the end
        Assert.Null(ShownBusinessName.From("e" + string.Concat(Enumerable.Repeat("\u0301", 159))));                         // one endless grapheme
    }

    /// <summary>The post-condition holds for any text, not only for the examples: every pair of a dot or separator variant with its neighbours, and random mixtures.</summary>
    [Fact]
    public void The_result_is_harmless_for_any_text()
    {
        string[] parts = ["a", "Ş", "1", "555123456", ".", "\u3002", "\uFF0E", "\uFF61", "\u2024", "\uFE52", "\u2026", "\u2488", "/", "\uFF0F", "\\", "@", "\uFF20", ":", "\uFF1A",
            "\u2100", "(", ")", "-", "+", " ", "\u00A0", "\u200B", "\uFE0F", "\u034F", "\u3164", "\u2800", "\u202E", "\u0301", "\r", "\n", "\t", "<", "&", "\uD800", "\U0001F600"];
        var random = new Random(20261223); // fixed: a failure repeats
        for (var i = 0; i < 20_000; i++)
        {
            var name = new StringBuilder();
            for (var n = random.Next(1, 30); n > 0; n--)
            {
                name.Append(parts[random.Next(parts.Length)]);
            }

            if (ShownBusinessName.From(name.ToString()) is { } shown)
            {
                Assert.True(ShownBusinessName.IsHarmless(shown) && shown.EnumerateRunes().Count() <= ShownBusinessName.MaxCodePoints && shown == shown.Trim(),
                    string.Join(' ', name.ToString().Select(static c => ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture))));
            }
        }
    }
}
