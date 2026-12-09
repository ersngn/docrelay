using DocRelay.Workspaces.Domain.Workspaces;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>W01 request rules (FR-002, owner decision D-5; design §8): name, locale, country, time zone and currency.</summary>
public sealed class WorkspaceRulesTests
{
    [Theory]
    [InlineData("Acme", WorkspaceFieldProblem.None, "Acme")]
    [InlineData("  Çağrı Ünlü Hukuk Bürosu  ", WorkspaceFieldProblem.None, "Çağrı Ünlü Hukuk Bürosu")]
    [InlineData("İstanbul Iğdır şubesi", WorkspaceFieldProblem.None, "İstanbul Iğdır şubesi")]
    [InlineData("日本の事務所", WorkspaceFieldProblem.None, "日本の事務所")]
    [InlineData("Cafe\u0301", WorkspaceFieldProblem.None, "Café")] // NFC
    [InlineData(null, WorkspaceFieldProblem.Required, "")]
    [InlineData("", WorkspaceFieldProblem.Required, "")]
    [InlineData("   ", WorkspaceFieldProblem.Required, "")]
    [InlineData("\u00a0\u00a0", WorkspaceFieldProblem.Required, "")] // NBSP only
    [InlineData("a\u0000b", WorkspaceFieldProblem.Invalid, "")] // control
    [InlineData("a\u202eb", WorkspaceFieldProblem.Invalid, "")] // bidi override (format)
    [InlineData("a\ue000b", WorkspaceFieldProblem.Invalid, "")] // private use
    [InlineData("a\u2028b", WorkspaceFieldProblem.Invalid, "")] // line separator
    public void Names_are_normalized_and_checked_before_any_reservation(string? raw, WorkspaceFieldProblem expected, string normalized)
    {
        Assert.Equal(expected, WorkspaceRules.CheckName(raw, out var actual));
        Assert.Equal(normalized, actual);
    }

    /// <summary>Built at run time: theory data is serialized as UTF-8, which would replace a lone surrogate before the test.</summary>
    [Fact]
    public void A_lone_surrogate_is_invalid_and_never_an_exception()
    {
        Assert.Equal(WorkspaceFieldProblem.Invalid, WorkspaceRules.CheckName(new string((char)0xD800, 1), out _));
        Assert.Equal(WorkspaceFieldProblem.Invalid, WorkspaceRules.CheckName("a" + (char)0xDC00 + "b", out _));
        Assert.Equal(WorkspaceFieldProblem.Invalid, WorkspaceRules.CheckName("ab" + (char)0xD83D, out _));
    }

    [Fact]
    public void Name_length_counts_unicode_code_points()
    {
        var astral = "\U0001F600"; // two UTF-16 units, one code point
        Assert.Equal(WorkspaceFieldProblem.None, WorkspaceRules.CheckName(string.Concat(Enumerable.Repeat(astral, 160)), out _));
        Assert.Equal(WorkspaceFieldProblem.TooLong, WorkspaceRules.CheckName(string.Concat(Enumerable.Repeat(astral, 161)), out _));
        Assert.Equal(WorkspaceFieldProblem.None, WorkspaceRules.CheckName(new string('a', 160), out _));
        Assert.Equal(WorkspaceFieldProblem.TooLong, WorkspaceRules.CheckName(new string('a', 161), out _));
        Assert.Equal(WorkspaceFieldProblem.None, WorkspaceRules.CheckName("a\u200db", out _)); // ZWJ is allowed inside a name
    }

    [Theory]
    [InlineData("tr", true)]
    [InlineData("en", true)]
    [InlineData("TR", false)]
    [InlineData("de", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_TR_and_EN_are_locales(string? value, bool expected) => Assert.Equal(expected, WorkspaceRules.IsLocale(value));

    [Theory]
    [InlineData("TR", true)]
    [InlineData("US", true)]
    [InlineData("DE", true)]
    [InlineData("tr", false)] // exact upper case
    [InlineData("XX", false)] // not assigned
    [InlineData("EU", false)] // reserved, not officially assigned
    [InlineData("UK", false)] // exceptionally reserved; GB is the code
    [InlineData("TUR", false)]
    [InlineData(null, false)]
    public void Billing_countries_are_officially_assigned_alpha_2_codes(string? value, bool expected) =>
        Assert.Equal(expected, WorkspaceRules.IsCountry(value));

    [Fact]
    public void The_pinned_country_list_has_the_249_assigned_codes()
    {
        Assert.Equal(249, WorkspaceRules.Countries.Count);
        Assert.All(WorkspaceRules.Countries, static c => Assert.Matches("^[A-Z]{2}$", c));
    }

    [Theory]
    [InlineData("Europe/Istanbul", true)]
    [InlineData("America/New_York", true)]
    [InlineData("Etc/UTC", true)]
    [InlineData("Asia/Istanbul", false)] // a link
    [InlineData("UTC", false)] // a link
    [InlineData("europe/istanbul", false)]
    [InlineData("Mars/Olympus", false)]
    [InlineData("", false)]
    public void Time_zones_are_pinned_iana_locations(string value, bool expected) => Assert.Equal(expected, WorkspaceRules.IsTimeZone(value));

    [Theory]
    [InlineData("TR", "TRY")]
    [InlineData("US", "USD")]
    [InlineData("DE", "USD")]
    [InlineData("GB", "USD")]
    public void The_currency_preview_is_TRY_for_Turkey_and_USD_otherwise(string country, string currency) =>
        Assert.Equal(currency, WorkspaceRules.CurrencyFor(country));

    [Fact]
    public void The_currency_preview_needs_an_accepted_country() =>
        Assert.Throws<ArgumentException>(() => WorkspaceRules.CurrencyFor("XX"));
}

/// <summary>The server-generated slug (owner decision D-6).</summary>
public sealed class WorkspaceSlugTests
{
    private static readonly Guid Id = Guid.Parse("01939f00-1234-7abc-8def-0123456789ab");

    [Theory]
    [InlineData("Çağrı Ünlü Hukuk Bürosu", "cagri-unlu-hukuk-burosu")]
    [InlineData("İSTANBUL ışık ŞUBE", "istanbul-isik-sube")]
    [InlineData("Café & Co.", "cafe-co")]
    [InlineData("  --Acme--  ", "acme")]
    [InlineData("日本の事務所", "workspace")] // nothing foldable
    [InlineData("!!!", "workspace")]
    public void The_prefix_is_a_turkish_aware_ascii_fold(string name, string prefix) => Assert.Equal(prefix, WorkspaceSlug.Prefix(name));

    [Fact]
    public void The_suffix_is_the_full_128_bit_id_in_crockford_base32_and_never_truncated()
    {
        var slug = WorkspaceSlug.Create(new string('x', 500), Id);
        var suffix = slug[(slug.LastIndexOf('-') + 1)..];
        Assert.Equal(26, suffix.Length);
        Assert.Equal(WorkspaceSlug.EncodeId(Id), suffix);
        Assert.True(slug.Length <= 100, slug);
        Assert.Equal(WorkspaceSlug.MaxPrefixLength, slug.Length - 27);
        Assert.Matches("^[0-9a-hjkmnp-tv-z]{26}$", suffix);
    }

    [Fact]
    public void The_encoding_is_injective_and_the_slug_is_stable_for_a_reservation()
    {
        Assert.Equal(WorkspaceSlug.Create("Acme", Id), WorkspaceSlug.Create("Acme", Id));
        var ids = Enumerable.Range(0, 5000).Select(_ => Guid.CreateVersion7()).ToList();
        Assert.Equal(ids.Count, ids.Select(WorkspaceSlug.EncodeId).Distinct().Count());
        Assert.NotEqual(WorkspaceSlug.Create("Acme", ids[0]), WorkspaceSlug.Create("Acme", ids[1]));
    }

    [Fact]
    public void A_long_prefix_never_ends_with_a_hyphen()
    {
        var prefix = WorkspaceSlug.Prefix(string.Join(" ", Enumerable.Repeat("abcde", 30)));
        Assert.True(prefix.Length <= WorkspaceSlug.MaxPrefixLength);
        Assert.False(prefix.EndsWith('-'));
    }
}
