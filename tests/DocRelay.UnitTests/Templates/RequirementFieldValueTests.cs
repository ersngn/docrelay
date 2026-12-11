using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>T01 TM rows for numbers (C-1), dates (C-3), relations and uniqueness (C-8), and canonical output.</summary>
public sealed class RequirementFieldValueTests
{
    private static string Number(string min = "", string max = "", int scale = 6)
    {
        var parts = new List<string> { "\"schemaVersion\":1" };
        if (min.Length > 0)
        {
            parts.Add($"\"min\":{min}");
        }

        if (max.Length > 0)
        {
            parts.Add($"\"max\":{max}");
        }

        parts.Add($"\"scale\":{scale}");
        return "[{\"fieldKey\":\"n\",\"label\":\"N\",\"isRequired\":true,\"position\":0,\"type\":\"number\",\"config\":{" + string.Join(',', parts) + "}}]";
    }

    [Theory] // TM-18
    [InlineData("0.1", 6, "0.1")]
    [InlineData("0.000001", 6, "0.000001")]
    [InlineData("999999999.999999", 6, "999999999.999999")]
    [InlineData("-0", 0, "0")]
    [InlineData("-0.0e5", 0, "0")]
    [InlineData("1E2", 0, "100")]
    [InlineData("1.50", 1, "1.5")]
    [InlineData("15e-1", 1, "1.5")]
    [InlineData("-12.25", 2, "-12.25")]
    public void Number_bounds_are_canonical_decimals(string raw, int scale, string canonical)
    {
        var outcome = Parse(Number(min: raw, scale: scale));
        Assert.True(outcome.Succeeded);
        var field = outcome.Fields.Single();
        Assert.Contains($"\"min\":{canonical},", field.CanonicalConfigJson, StringComparison.Ordinal);
        Assert.Equal(decimal.Parse(canonical, System.Globalization.CultureInfo.InvariantCulture), Assert.IsType<NumberFieldConfig>(field.Field.Config).Min);
    }

    [Theory] // TM-19
    [InlineData("1234567890.123456")]
    [InlineData("1234567890123456")]
    [InlineData("1234567890123456789012345678901")]
    [InlineData("1e15")]
    [InlineData("1e400")]
    [InlineData("1e-7")]
    [InlineData("0.1000000000000000000000000000001")]
    [InlineData("1e1000000")]
    [InlineData("1e-1000000000000")]
    public void Number_bounds_outside_the_envelope_are_invalid_format(string raw) =>
        Assert.Equal([("fields[0].config.min", "INVALID_FORMAT")], Errors(Parse(Number(min: raw))));

    [Theory] // TM-20
    [InlineData("1.25", "", 1, "fields[0].config.min")]
    [InlineData("", "9999999999", 6, "fields[0].config.max")]
    public void Bound_relations_with_scale_and_magnitude_are_422(string min, string max, int scale, string path)
    {
        var outcome = Parse(Number(min, max, scale));
        Assert.Equal([(path, "OUT_OF_RANGE")], Errors(outcome));
        Assert.All(outcome.Problems, static p => Assert.Equal(RequirementFieldProblemClass.RuleViolation, p.Class));
    }

    [Theory] // TM-20
    [InlineData("1.25", "", 2)]
    [InlineData("", "999999999", 6)]
    public void Bound_relations_hold(string min, string max, int scale) => Assert.True(Parse(Number(min, max, scale)).Succeeded);

    [Fact] // TM-14
    public void Min_greater_than_max_is_422_and_equal_is_accepted()
    {
        Assert.Equal([("fields[0].config.max", "OUT_OF_RANGE")], Errors(Parse(Number("5", "-5", 0))));
        Assert.True(Parse(Number("-5", "-5", 0)).Succeeded);

        var date = Field(RequirementFieldType.Date);
        date["config"]!["min"] = "2026-02-01";
        date["config"]!["max"] = "2026-01-31";
        Assert.Equal([("fields[0].config.max", "OUT_OF_RANGE")], Errors(Parse(date)));
        date["config"]!["max"] = "2026-02-01";
        Assert.True(Parse(date).Succeeded);

        var text = Field(RequirementFieldType.LongText);
        text["config"]!["minLength"] = 5;
        text["config"]!["maxLength"] = 5;
        Assert.True(Parse(text).Succeeded);
    }

    [Theory] // TM-22
    [InlineData("0001-01-01", null)]
    [InlineData("9999-12-31", null)]
    [InlineData("2024-02-29", null)]
    [InlineData("2023-02-29", "INVALID_FORMAT")]
    [InlineData("2026-13-01", "INVALID_FORMAT")]
    [InlineData("2026-1-1", "INVALID_FORMAT")]
    [InlineData("2026-01-01T00:00:00Z", "INVALID_FORMAT")]
    [InlineData("+002026-01-01", "INVALID_FORMAT")]
    [InlineData("0000-01-01", "INVALID_FORMAT")]
    [InlineData("２０２６-01-01", "INVALID_FORMAT")]
    public void Date_bounds(string text, string? code)
    {
        var field = Field(RequirementFieldType.Date);
        field["config"]!["min"] = text;
        var outcome = Parse(field);
        if (code is null)
        {
            Assert.True(outcome.Succeeded);
            Assert.Contains($"\"min\":\"{text}\"", outcome.Fields.Single().CanonicalConfigJson, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal([("fields[0].config.min", code)], Errors(outcome));
        }
    }

    [Fact] // TM-15
    public void Uniqueness_is_ordinal_without_case_folding()
    {
        var file = Field(RequirementFieldType.File);
        file["config"]!["allowedMime"] = new JsonArray("application/pdf", "text/csv", "application/pdf");
        Assert.Equal([("fields[0].config.allowedMime[2]", "INVALID")], Errors(Parse(file)));

        static JsonObject Choice(params (string Value, string Label)[] options)
        {
            var field = Field(RequirementFieldType.SingleChoice);
            field["config"]!["options"] = new JsonArray([.. options.Select(static o => (JsonNode)new JsonObject { ["value"] = o.Value, ["label"] = o.Label })]);
            return field;
        }

        Assert.True(Parse(Choice(("A", "x"), ("a", "y"))).Succeeded);
        Assert.True(Parse(Choice(("1", "kıl"), ("2", "kil"))).Succeeded);
        Assert.True(Parse(Choice(("1", "Evet"), ("2", "evet"))).Succeeded);
        Assert.Equal([("fields[0].config.options[1].label", "INVALID")], Errors(Parse(Choice(("1", "Evet"), ("2", "Evet ")))));
        Assert.Equal([("fields[0].config.options[1].value", "INVALID")], Errors(Parse(Choice(("1", "a"), ("1", "b")))));
        Assert.Equal([("fields[0].config.options[1].label", "INVALID")], Errors(Parse(Choice(("1", "é"), ("2", "é")))));
    }

    [Fact] // TM-27
    public void Canonical_output_is_independent_of_member_order_whitespace_and_escapes()
    {
        const string a = """[{"fieldKey":"k","label":"Ş","helpText":"x","isRequired":false,"position":1,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"v","label":"L"}]}}]""";
        const string b = """ [ { "config" : { "options" : [ { "label" : "L" , "value" : "v" } ] , "schemaVersion" : 1.0 } , "type" : "single_choice" , "position" : 1e0 , "isRequired" : false , "helpText" : "x" , "label" : "Ş" , "fieldKey" : "k" } ] """;
        var first = Parse(a).Fields.Single();
        var second = Parse(b).Fields.Single();
        Assert.Equal(first.CanonicalFieldJson, second.CanonicalFieldJson);
        Assert.Equal(first.CanonicalConfigJson, second.CanonicalConfigJson);
        Assert.Equal(a[1..^1], first.CanonicalFieldJson);
    }

    [Fact] // §8 writer escaping: quotes, backslash, LF, TAB; non-ASCII and <>& unescaped
    public void Canonical_writer_escapes_are_total_and_fixed()
    {
        var field = Parse(WithRawMember("helpText", "\"q\\\"b\\\\n\\nt\\t<>&ş\\uD83D\\uDE00\"")).Fields.Single();
        Assert.Contains("\"helpText\":\"q\\\"b\\\\n\\nt\\t<>&ş\U0001F600\"", field.CanonicalFieldJson, StringComparison.Ordinal);
    }
}
