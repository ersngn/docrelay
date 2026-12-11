using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>T01 TM rows for the ADR-020 C-4, C-6 and C-7 text policy (MA-1 option A). Raw JSON escapes are explicit.</summary>
public sealed class RequirementFieldTextTests
{
    private static string Str(string jsonEscapedBody) => "\"" + jsonEscapedBody + "\"";

    private static string Repeat(string escaped, int count) => string.Concat(Enumerable.Repeat(escaped, count));

    private static string OptionJson(string valueRaw, string labelRaw) =>
        WithRawConfigMember(RequirementFieldType.SingleChoice, "options", $"[{{\"value\":{valueRaw},\"label\":{labelRaw}}}]");

    [Theory] // TM-50
    [InlineData(160, "", null)]
    [InlineData(160, " ", "TOO_LONG")]
    [InlineData(158, "  ", null)]
    [InlineData(161, "", "TOO_LONG")]
    public void Label_received_and_canonical_limits(int letters, string trailing, string? code)
    {
        var outcome = Parse(WithRawMember("label", Str(new string('a', letters) + trailing)));
        if (code is null)
        {
            Assert.True(outcome.Succeeded);
            Assert.Equal(letters, outcome.Fields.Single().Field.Label.Length);
        }
        else
        {
            Assert.Equal([("fields[0].label", code)], Errors(outcome));
        }
    }

    [Fact] // TM-72
    public void HelpText_CRLF_inside_the_text_checks_received_then_canonical_length()
    {
        var ok = Parse(WithRawMember("helpText", Str(new string('a', 1000) + "\\r\\n" + new string('a', 998))));
        Assert.True(ok.Succeeded);
        Assert.Equal(1999, ok.Fields.Single().Field.HelpText!.Length);
        Assert.DoesNotContain('\r', ok.Fields.Single().Field.HelpText!);

        var tooLong = Parse(WithRawMember("helpText", Str(new string('a', 1000) + "\\r\\n" + new string('a', 999))));
        Assert.Equal([("fields[0].helpText", "TOO_LONG")], Errors(tooLong));
    }

    [Fact] // TM-51
    public void HelpText_line_endings_tab_and_controls()
    {
        var text = Parse(WithRawMember("helpText", Str("a\\r\\nb\\rc\\nd\\te"))).Fields.Single();
        Assert.Equal("a\nb\nc\nd\te", text.Field.HelpText);
        Assert.Contains("\"helpText\":\"a\\nb\\nc\\nd\\te\"", text.CanonicalFieldJson, StringComparison.Ordinal);
        Assert.Equal([("fields[0].helpText", "INVALID")], Errors(Parse(WithRawMember("helpText", Str("a\\u0001b")))));
    }

    [Fact] // TM-73
    public void Nfc_expansion_beyond_the_limit_is_rejected_on_the_canonical_length()
    {
        Assert.Equal([("fields[0].label", "TOO_LONG")], Errors(Parse(WithRawMember("label", Str(Repeat("\\u0958", 160))))));
        Assert.Equal([("fields[0].config.options[0].label", "TOO_LONG")], Errors(Parse(OptionJson(Str("v"), Str(Repeat("\\uFB2C", 160))))));
        Assert.True(Parse(WithRawMember("label", Str(Repeat("\\u0958", 80)))).Succeeded);
    }

    [Fact] // TM-83
    public void Step_5_order_canonical_length_before_member_rules()
    {
        Assert.Equal([("fields[0].label", "TOO_LONG")], Errors(Parse(WithRawMember("label", Str(Repeat("\\u0958", 159) + "\\u0001")))));
    }

    [Theory] // TM-74, TM-49, TM-11
    [InlineData("label", "\\u0085", "REQUIRED")]
    [InlineData("label", "\\u3000 \\t", "REQUIRED")]
    [InlineData("label", "a\\u0085b", "INVALID")]
    [InlineData("label", "a\\u2028b", "INVALID")]
    [InlineData("label", "a\\u0001b", "INVALID")]
    [InlineData("label", "", "REQUIRED")]
    public void Field_label_text_order(string member, string raw, string code) =>
        Assert.Equal([($"fields[0].{member}", code)], Errors(Parse(WithRawMember(member, Str(raw)))));

    [Theory] // TM-74, TM-11, C-7
    [InlineData(" \\t", "REQUIRED")]
    [InlineData(" a", "INVALID_FORMAT")]
    [InlineData("a\\u00A0", "INVALID_FORMAT")]
    [InlineData("a\\u0001", "INVALID")]
    public void Option_value_rules(string raw, string code) =>
        Assert.Equal([("fields[0].config.options[0].value", code)], Errors(Parse(OptionJson(Str(raw), Str("Label")))));

    [Fact] // TM-11
    public void Labels_are_trimmed_with_the_explicit_W_set()
    {
        var outcome = Parse(WithRawMember("label", Str("\\u00A0 Label\\u3000")));
        Assert.Equal("Label", outcome.Fields.Single().Field.Label);
    }

    [Fact] // TM-48
    public void Format_characters_are_not_whitespace_and_are_accepted()
    {
        Assert.Equal("\uFEFF", Parse(WithRawMember("label", Str("\\uFEFF"))).Fields.Single().Field.Label);
        Assert.Equal("\u200B", Parse(WithRawMember("label", Str("\\u200B"))).Fields.Single().Field.Label);
    }

    [Fact] // TM-12
    public void Nul_and_unpaired_surrogates_are_rejected_per_member()
    {
        Assert.Equal([("fields[0].label", "INVALID")], Errors(Parse(WithRawMember("label", Str("a\\u0000")))));
        Assert.Equal([("fields[0].label", "INVALID")], Errors(Parse(WithRawMember("label", Str(new string('a', 160) + "\\u0000"))))); // step 2 precedes step 3
        Assert.Equal([("fields[0].fieldKey", "INVALID")], Errors(Parse(WithRawMember("fieldKey", Str("a\\u0000")))));
        Assert.Equal([("fields[0].label", "INVALID_FORMAT")], Errors(Parse(WithRawMember("label", Str("a\\ud800")))));
        Assert.Equal([("fields[0].helpText", "INVALID_FORMAT")], Errors(Parse(WithRawMember("helpText", Str("\\udc00x")))));
        Assert.Equal([("fields[0].config.options[0].value", "INVALID_FORMAT")], Errors(Parse(OptionJson(Str("\\ud800"), Str("L")))));
        Assert.Equal([("fields[0].config.options[0].value", "INVALID")], Errors(Parse(OptionJson(Str("\\u0000"), Str("L")))));
    }

    [Fact] // TM-13
    public void Labels_and_help_text_are_stored_nfc_while_option_values_are_unchanged()
    {
        var outcome = Parse(WithRawMember("helpText", Str("e\\u0301"))).Fields.Single();
        Assert.Equal("é", outcome.Field.HelpText);
        var option = Parse(OptionJson(Str("e\\u0301"), Str("e\\u0301"))).Fields.Single();
        var choice = Assert.IsType<SingleChoiceFieldConfig>(option.Field.Config).Options.Single();
        Assert.Equal("é", choice.Value);
        Assert.Equal("é", choice.Label);
    }

    [Fact] // TM-80
    public void Supplementary_characters_count_as_one_code_point_and_escapes_equal_raw_text()
    {
        Assert.True(Parse(WithRawMember("label", Str(Repeat("\\uD83D\\uDE00", 160)))).Succeeded);
        Assert.Equal([("fields[0].label", "TOO_LONG")], Errors(Parse(WithRawMember("label", Str(Repeat("\\uD83D\\uDE00", 161))))));

        var escaped = Parse(WithRawMember("label", Str("\\u015Fe\\u0301"))).Fields.Single().CanonicalFieldJson;
        var raw = Parse(WithRawMember("label", Str("şé"))).Fields.Single().CanonicalFieldJson;
        Assert.Equal(raw, escaped);
        Assert.Contains("\"label\":\"şé\"", raw, StringComparison.Ordinal);
    }

    [Fact] // TM-06 text received limits
    public void Text_member_received_limits()
    {
        Assert.True(Parse(WithRawMember("fieldKey", Str(new string('a', 80)))).Succeeded);
        Assert.Equal([("fields[0].fieldKey", "TOO_LONG")], Errors(Parse(WithRawMember("fieldKey", Str(new string('a', 81))))));
        Assert.Equal([("fields[0].fieldKey", "REQUIRED")], Errors(Parse(WithRawMember("fieldKey", Str("")))));
        Assert.True(Parse(WithRawMember("helpText", Str(new string('a', 2000)))).Succeeded);
        Assert.Equal([("fields[0].helpText", "TOO_LONG")], Errors(Parse(WithRawMember("helpText", Str(new string('a', 2001))))));
        Assert.True(Parse(OptionJson(Str(new string('v', 80)), Str(new string('l', 160)))).Succeeded);
        Assert.Equal([("fields[0].config.options[0].value", "TOO_LONG"), ("fields[0].config.options[0].label", "TOO_LONG")],
            Errors(Parse(OptionJson(Str(new string('v', 81)), Str(new string('l', 161))))));
    }
}
