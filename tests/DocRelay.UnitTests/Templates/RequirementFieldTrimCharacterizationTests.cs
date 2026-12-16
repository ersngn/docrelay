using System.Text;
using DocRelay.Templates.Domain.RequirementFields;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T01-T03 (architect review A5/A6, MINOR-1): characterization of the Domain W trimming and the public CheckText on
/// inputs the codec never produces, pinned before any optimization. Every W code point at leading, trailing, both and
/// interior positions; supplementary scalars next to the edges; an unpaired surrogate (today: replaced by U+FFFD).
/// </summary>
public sealed class RequirementFieldTrimCharacterizationTests
{
    private static readonly int[] W =
        [0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x20, 0x85, 0xA0, 0x1680, .. Enumerable.Range(0x2000, 11), 0x2028, 0x2029, 0x202F, 0x205F, 0x3000];

    [Fact]
    public void Every_W_code_point_is_trimmed_at_the_edges_and_kept_inside()
    {
        foreach (var w in W)
        {
            var s = ((char)w).ToString();
            Assert.Equal("ab", RequirementFieldRules.TrimW(s + "ab"));
            Assert.Equal("ab", RequirementFieldRules.TrimW("ab" + s));
            Assert.Equal("ab", RequirementFieldRules.TrimW(s + s + "ab" + s));
            Assert.Equal("a" + s + "b", RequirementFieldRules.TrimW(s + "a" + s + "b" + s));
            Assert.Equal("", RequirementFieldRules.TrimW(s + s));
        }
    }

    [Fact]
    public void Non_W_format_characters_and_supplementary_scalars_at_the_edges_are_kept()
    {
        Assert.Equal("\ufeffa\u200b", RequirementFieldRules.TrimW(" \ufeffa\u200b "));
        Assert.Equal("\U0001F600a\U0001F600", RequirementFieldRules.TrimW("\u3000\U0001F600a\U0001F600\u0085"));
        Assert.Equal("", RequirementFieldRules.TrimW(""));
        Assert.Equal("\u180e", RequirementFieldRules.TrimW("\u180e"));
    }

    [Fact]
    public void Random_valid_strings_match_a_rune_list_reference()
    {
        var pool = new[] { "a", " ", "\u3000", "\u0085", "\u2028", "\U0001F600", "e\u0301", "\uFEFF", "\t", "\u00A0", ((char)0xD800).ToString(), ((char)0xDC00).ToString() };
        var random = new Random(20261212);
        for (var i = 0; i < 20_000; i++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(0, 9)).Select(_ => pool[random.Next(pool.Length)]));
            Assert.Equal(Reference(text), RequirementFieldRules.TrimW(text));
        }
    }

    [Fact] // MINOR-1, A6: the decided behaviour of the public Domain API on an unpaired surrogate (never reached from the codec)
    public void An_unpaired_surrogate_is_replaced_by_U_FFFD_today()
    {
        var high = "a" + (char)0xD800;
        Assert.Equal("a\ufffd", RequirementFieldRules.TrimW(high));
        Assert.Equal(FieldViolation.None, RequirementFieldRules.CheckText(TextMember.Label, high, out var canonical));
        Assert.Equal("a\ufffd", canonical);
        Assert.Equal("\ufffda", RequirementFieldRules.TrimW((char)0xDC00 + "a"));

        // Interior and reversed positions (confirmation review m1): the replacement happens anywhere, not only at the edges.
        var hi = (char)0xD800;
        var lo = (char)0xDC00;
        Assert.Equal("a\uFFFDb", RequirementFieldRules.TrimW("a" + hi + "b"));
        Assert.Equal("\uFFFD\uFFFD", RequirementFieldRules.TrimW(lo.ToString() + hi));
        Assert.Equal("a\uFFFDb", RequirementFieldRules.TrimW(" a" + lo + "b "));
        Assert.Equal(FieldViolation.None, RequirementFieldRules.CheckText(TextMember.Label, "a" + hi + "b", out var inner));
        Assert.Equal("a\uFFFDb", inner);
        Assert.Equal(FieldViolation.None, RequirementFieldRules.CheckText(TextMember.HelpText, " a" + lo + "b ", out var help));
        Assert.Equal("a\uFFFDb", help);
    }

    private static string Reference(string text)
    {
        var runes = text.EnumerateRunes().ToList();
        var start = 0;
        var end = runes.Count;
        while (start < end && W.Contains(runes[start].Value))
        {
            start++;
        }

        while (end > start && W.Contains(runes[end - 1].Value))
        {
            end--;
        }

        var builder = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            builder.Append(runes[i].ToString());
        }

        return builder.ToString();
    }
}

/// <summary>
/// T01-T03 Stage A O-1 (approved 2026-12-12): TrimW returns the original instance when nothing is trimmed (no allocation)
/// and allocates only the result substring otherwise. Semantics are pinned by the characterization tests above and DT-1.
/// </summary>
public sealed class RequirementFieldTrimAllocationTests
{
    private static long Allocated(Func<string> action)
    {
        _ = action(); // warm
        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("\ufeffa\u200b")]
    [InlineData("e\u0301 x \u3000 y")]
    [InlineData("")]
    public void Nothing_to_trim_returns_the_same_instance_without_allocating(string text)
    {
        Assert.Same(text, RequirementFieldRules.TrimW(text));
        Assert.Equal(0, Allocated(() => RequirementFieldRules.TrimW(text)));
    }

    [Fact]
    public void Supplementary_text_without_edge_whitespace_is_returned_as_is()
    {
        var text = string.Concat(Enumerable.Repeat("\U0001F600", 157));
        Assert.Same(text, RequirementFieldRules.TrimW(text));
        Assert.Equal(0, Allocated(() => RequirementFieldRules.TrimW(text)));
    }

    [Fact]
    public void Trimming_allocates_only_the_result_string()
    {
        var text = "\u3000\u0085 " + new string('a', 150) + " \u3000";
        var result = RequirementFieldRules.TrimW(text);
        Assert.Equal(new string('a', 150), result);
        Assert.True(Environment.Is64BitProcess, "the expected size below is the 64-bit string layout");
        // One string of 150 UTF-16 code units: 22 bytes of header and length plus 2 bytes per unit, rounded to 8.
        Assert.Equal((22 + (2 * 150) + 7) & ~7, Allocated(() => RequirementFieldRules.TrimW(text)));
    }
}

/// <summary>
/// T01-T03 Stage A O-2 (approved 2026-12-12): the C-6 checks on already-canonical text allocate nothing beyond the required
/// NFC call (no LINQ, no boxed rune enumerators, no closures) and return the received instance as the canonical text.
/// </summary>
public sealed class RequirementFieldCheckTextAllocationTests
{
    [Theory]
    [InlineData(TextMember.Label, "Vergi levhas\u0131 \U0001F600")]
    [InlineData(TextMember.OptionLabel, "Anonim \u015eirket")]
    [InlineData(TextMember.HelpText, "line one\nline\ttwo")]
    [InlineData(TextMember.OptionValue, "as_1")]
    [InlineData(TextMember.FieldKey, "vergi_levhasi")]
    public void Canonical_text_is_checked_without_allocating(TextMember member, string text)
    {
        Assert.Equal(FieldViolation.None, RequirementFieldRules.CheckText(member, text, out var canonical));
        Assert.Same(text, canonical);
        // The only allowed allocation is the required NFC call itself (C-6; labels and help texts): the runtime's
        // string.Normalize allocates a small constant for non-ASCII input even when it returns the same instance.
        var normalized = member is TextMember.Label or TextMember.OptionLabel or TextMember.HelpText;
        var nfc = normalized ? Allocated(() => text.Normalize(System.Text.NormalizationForm.FormC)) : 0;
        Assert.Equal(nfc, Allocated(() => RequirementFieldRules.CheckText(member, text, out _)));
    }

    private static long Allocated(Action action)
    {
        action(); // warm
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}

/// <summary>
/// T01-T03 Stage A O-4 (approved 2026-12-12): error paths are built only when a problem is reported. On input that validates
/// without problems, the allocation does not depend on the path prefix (every eager path string would contain it). Paths of
/// reported problems are pinned by DT-1 across prefixes and caps.
/// </summary>
public sealed class RequirementFieldPathAllocationTests
{
    /// <summary>
    /// The minimum of five warmed measurements. A parse rents buffers from the process-wide <c>ArrayPool</c>; another thread
    /// (or pool trimming) can take them between measurements and make one call allocate a fresh buffer (TEST-STABILITY-01,
    /// T02-T01 evidence §20.6). Such misses only add bytes to some calls, while a prefix-dependent path string adds bytes to
    /// every call, so the minimum keeps the exact comparison's sensitivity.
    /// </summary>
    private static long Allocated(string prefix, byte[] input)
    {
        _ = RequirementFieldTestData.Codec.ParseList(input, prefix, 10);
        var minimum = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var outcome = RequirementFieldTestData.Codec.ParseList(input, prefix, 10);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(outcome.Succeeded);
            minimum = Math.Min(minimum, allocated);
        }

        return minimum;
    }

    [Fact]
    public void A_successful_parse_builds_no_path_strings()
    {
        var input = System.Text.Encoding.UTF8.GetBytes("""
            [{"fieldKey":"a","label":"A","helpText":"h","isRequired":true,"position":0,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"x","label":"X"},{"value":"y","label":"Y"}]}},
             {"fieldKey":"b","label":"B","isRequired":true,"position":1,"type":"file","config":{"schemaVersion":1,"maxFiles":1,"maxBytes":10,"allowedMime":["text/csv"]}}]
            """);
        Assert.Equal(Allocated("f", input), Allocated(new string('p', 190), input));
    }
}
