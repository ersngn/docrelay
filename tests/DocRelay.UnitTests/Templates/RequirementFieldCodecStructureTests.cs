using System.Text;
using System.Text.Json.Nodes;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>T01 TM rows for the codec parser, stages and error collection (ADR-020 C-2, C-5).</summary>
public sealed class RequirementFieldCodecStructureTests
{
    public static TheoryData<RequirementFieldType> AllTypes => new(Enum.GetValues<RequirementFieldType>());

    [Theory] // TM-01
    [MemberData(nameof(AllTypes))]
    public void Minimal_valid_field_of_each_type_succeeds_with_canonical_output(RequirementFieldType type)
    {
        var outcome = Parse(Field(type));

        Assert.True(outcome.Succeeded);
        var field = Assert.Single(outcome.Fields);
        Assert.Equal(type, field.Field.Config.Type);
        Assert.Equal(Wire(type), field.TypeWireValue);
        Assert.Equal(1, field.ConfigVersion);
        Assert.StartsWith("{\"schemaVersion\":1", field.CanonicalConfigJson, StringComparison.Ordinal);
        Assert.Equal(Field(type).ToJsonString(), field.CanonicalFieldJson);
    }

    [Theory] // TM-02
    [InlineData("\"text\"", "INVALID")]
    [InlineData("\"File\"", "INVALID")]
    [InlineData("null", "INVALID")]
    [InlineData("1", "INVALID")]
    public void Unknown_or_mistyped_type_is_400_at_type(string raw, string code)
    {
        var outcome = Parse(WithRawMember("type", raw));
        Assert.Equal([("fields[0].type", code)], Errors(outcome));
        Assert.All(outcome.Problems, static p => Assert.Equal(RequirementFieldProblemClass.InvalidRequest, p.Class));
    }

    [Fact] // TM-02
    public void Missing_type_is_required()
    {
        var field = Field();
        field.Remove("type");
        Assert.Equal([("fields[0].type", "REQUIRED")], Errors(Parse(field)));
    }

    [Fact] // TM-03
    public void Another_variants_config_members_are_400_at_the_config_path()
    {
        var number = Field(RequirementFieldType.Number);
        number["config"] = Config(RequirementFieldType.ShortText);
        Assert.Contains(("fields[0].config", "INVALID"), Errors(Parse(number)));

        var file = Field(RequirementFieldType.File);
        file["config"]!.AsObject()["options"] = new JsonArray();
        Assert.Equal([("fields[0].config", "INVALID")], Errors(Parse(file)));
    }

    [Fact] // TM-04
    public void Type_after_config_gives_the_same_result()
    {
        const string ordered = """[{"fieldKey":"a","label":"L","isRequired":false,"position":0,"type":"date","config":{"schemaVersion":1}}]""";
        const string reordered = """[{"config":{"schemaVersion":1},"type":"date","position":0,"isRequired":false,"label":"L","fieldKey":"a"}]""";
        Assert.Equal(Parse(ordered).Fields.Single().CanonicalFieldJson, Parse(reordered).Fields.Single().CanonicalFieldJson);
    }

    [Theory] // TM-05
    [InlineData("""[{"fieldKey":"a","fieldKey":"b","label":"L","isRequired":false,"position":0,"type":"date","config":{"schemaVersion":1}}]""", "fields[0]")]
    [InlineData("""[{"fieldKey":"a","label":"L","isRequired":false,"position":0,"type":"date","config":{"schemaVersion":1,"schemaVersion":1}}]""", "fields[0].config")]
    [InlineData("""[{"fieldKey":"a","label":"L","isRequired":false,"position":0,"type":"single_choice","config":{"schemaVersion":1,"options":[{"value":"a","value":"b","label":"L"}]}}]""", "fields[0].config.options[0]")]
    public void Duplicate_member_is_400_at_the_containing_path(string json, string path) =>
        Assert.Equal([(path, "INVALID")], Errors(Parse(json)));

    [Theory] // TM-07
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("\"1\"")]
    public void SchemaVersion_other_than_1_is_invalid(string raw) =>
        Assert.Equal([("fields[0].config.schemaVersion", "INVALID")], Errors(Parse(WithRawConfigMember(RequirementFieldType.Date, "schemaVersion", raw))));

    [Fact] // TM-07
    public void SchemaVersion_missing_is_required_and_1_0_is_accepted()
    {
        var field = Field(RequirementFieldType.Date);
        field["config"]!.AsObject().Remove("schemaVersion");
        Assert.Equal([("fields[0].config.schemaVersion", "REQUIRED")], Errors(Parse(field)));
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.Date, "schemaVersion", "1.0")).Succeeded);
    }

    [Fact] // TM-08
    public void Unknown_member_name_is_never_echoed_and_paths_stay_short()
    {
        var name = new string('x', 300);
        var field = Field(RequirementFieldType.SingleChoice);
        field[name] = 1;
        field["config"]!.AsObject()[name] = 1;
        field["config"]!["options"]![0]!.AsObject()[name] = 1;
        var outcome = Parse(field);

        Assert.Equal([("fields[0]", "INVALID"), ("fields[0].config", "INVALID"), ("fields[0].config.options[0]", "INVALID")], Errors(outcome));
        Assert.All(outcome.Problems, static p => Assert.True(p.Path.Length <= 200));
    }

    [Theory] // TM-10, TM-67
    [InlineData("1.0", 1)]
    [InlineData("1e0", 1)]
    [InlineData("100e-2", 1)]
    [InlineData("0.5e1", 5)]
    public void Integral_lexemes_are_accepted_and_canonicalized(string raw, int expected)
    {
        var outcome = Parse(WithRawMember("position", raw));
        Assert.True(outcome.Succeeded);
        Assert.Equal(expected, outcome.Fields.Single().Field.Position);
        Assert.Contains($"\"position\":{expected},", outcome.Fields.Single().CanonicalFieldJson, StringComparison.Ordinal);
    }

    [Fact] // TM-10
    public void Negative_zero_is_zero() =>
        Assert.Contains("\"minLength\":0,", Parse(WithRawConfigMember(RequirementFieldType.ShortText, "minLength", "-0")).Fields.Single().CanonicalConfigJson, StringComparison.Ordinal);

    [Theory] // TM-10 (L), TM-67
    [InlineData("position", "1.5", "INVALID")]
    [InlineData("position", "1.0000000000000000000001", "INVALID")]
    public void Fractional_integer_values_are_invalid_decided_on_the_text(string member, string raw, string code) =>
        Assert.Equal([($"fields[0].{member}", code)], Errors(Parse(WithRawMember(member, raw))));

    [Theory] // TM-67
    [InlineData("maxFiles", "1e20", "OUT_OF_RANGE")]
    [InlineData("maxFiles", "-1e400", "OUT_OF_RANGE")]
    [InlineData("maxBytes", "2.5e7", null)]
    public void Integer_bounds_are_decided_without_expansion(string member, string raw, string? code)
    {
        var outcome = Parse(WithRawConfigMember(RequirementFieldType.File, member, raw));
        if (code is null)
        {
            Assert.True(outcome.Succeeded);
            Assert.Contains("\"maxBytes\":25000000,", outcome.Fields.Single().CanonicalConfigJson, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal([($"fields[0].config.{member}", code)], Errors(outcome));
        }
    }

    [Fact] // TM-16, TM-44
    public void A_400_problem_suppresses_every_422_problem_across_the_whole_input()
    {
        var relation = Field(RequirementFieldType.ShortText, 0);
        relation["config"]!["minLength"] = 10;
        relation["config"]!["maxLength"] = 5;
        var structural = Field(RequirementFieldType.Date, 1);
        structural["label"] = "";

        var outcome = Parse(relation, structural);
        Assert.Equal([("fields[1].label", "REQUIRED")], Errors(outcome));
        Assert.All(outcome.Problems, static p => Assert.Equal(RequirementFieldProblemClass.InvalidRequest, p.Class));

        var only = Parse(relation);
        Assert.Equal([("fields[0].config.maxLength", "OUT_OF_RANGE")], Errors(only));
        Assert.All(only.Problems, static p => Assert.Equal(RequirementFieldProblemClass.RuleViolation, p.Class));
    }

    [Fact] // TM-17
    public void Problems_are_capped_and_truncation_is_reported()
    {
        var field = Field(RequirementFieldType.SingleChoice);
        var options = new JsonArray();
        for (var i = 0; i < 100; i++)
        {
            options.Add(new JsonObject { ["value"] = "", ["label"] = "L" + i });
        }

        field["config"]!["options"] = options;
        var outcome = Parse(field);

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.Truncated);
        Assert.Equal(10, outcome.Problems.Length);
        Assert.Equal("fields[0].config.options[9].value", outcome.Problems[9].Path);
        Assert.Empty(outcome.Fields);
    }

    [Fact] // TM-43, TM-85
    public void Member_input_order_never_changes_the_listed_errors()
    {
        const string a = """[{"fieldKey":"","label":"","isRequired":1,"position":-1,"type":"date","config":{"schemaVersion":1}},{"fieldKey":"","label":"","isRequired":1,"position":-1,"type":"date","config":{"schemaVersion":1}},{"fieldKey":"","label":"","isRequired":1,"position":-1,"type":"date","config":{"schemaVersion":1}}]""";
        const string b = """[{"position":-1,"isRequired":1,"label":"","fieldKey":"","config":{"schemaVersion":1},"type":"date"},{"position":-1,"type":"date","isRequired":1,"label":"","config":{"schemaVersion":1},"fieldKey":""},{"config":{"schemaVersion":1},"label":"","fieldKey":"","position":-1,"isRequired":1,"type":"date"}]""";

        var first = Parse(a, maxProblems: 6);
        var second = Parse(b, maxProblems: 6);
        Assert.Equal(Errors(first), Errors(second));
        Assert.True(first.Truncated);
        Assert.Equal(6, first.Problems.Length);

        // Stopping happens at a field boundary: with cap 5, field 1 is evaluated completely before stopping.
        var capped = Parse(a, maxProblems: 5);
        Assert.Equal(5, capped.Problems.Length);
        Assert.True(capped.Truncated);
        Assert.Equal(Errors(Parse(b, maxProblems: 5)), Errors(capped));
    }

    [Fact] // TM-47
    public void Every_code_is_a_stable_field_error_code()
    {
        string[] inputs =
        [
            "not json", "{}", WithRawMember("type", "1"), WithRawMember("position", "1.5"), WithRawMember("label", "\"\""),
            WithRawConfigMember(RequirementFieldType.Number, "min", "1e400"),
            WithRawConfigMember(RequirementFieldType.Date, "min", "\"0000-01-01\""),
        ];
        foreach (var input in inputs)
        {
            Assert.All(Parse(input).Problems, static p => Assert.Contains(p.Code, FieldErrorCodes.All));
        }
    }

    [Fact] // TM-79
    public void More_than_100_fields_is_400_out_of_range_at_the_prefix()
    {
        var fields = Enumerable.Range(0, 101).Select(static i => Field(RequirementFieldType.Date, i % 100)).ToArray();
        Assert.Equal([("fields", "OUT_OF_RANGE")], Errors(Parse(fields)));
        Assert.True(Parse(fields[..100]).Succeeded);
    }

    [Theory] // TM-86
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    public void MaxProblems_outside_1_to_100_is_a_programming_error(int cap) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Codec.ParseList("[]"u8.ToArray(), "fields", cap));

    [Fact] // TM-87
    public void Input_that_is_not_well_formed_json_yields_one_problem_at_the_prefix()
    {
        byte[][] inputs =
        [
            Encoding.UTF8.GetBytes("[{"), [(byte)'[', (byte)'"', 0xC3, 0x28, (byte)'"', (byte)']'],
            Encoding.UTF8.GetBytes(new string('[', 6) + new string(']', 6)), Encoding.UTF8.GetBytes("""["\x"]"""), [],
        ];
        foreach (var input in inputs)
        {
            var outcome = Codec.ParseList(input, "fields", 10);
            Assert.Equal([("fields", "INVALID_FORMAT")], Errors(outcome));
        }
    }

    [Fact]
    public void Non_array_input_and_non_object_field_are_invalid()
    {
        Assert.Equal([("fields", "INVALID")], Errors(Parse("{}")));
        Assert.Equal([("fields[0]", "INVALID")], Errors(Parse("[1]")));
        Assert.True(Parse("[]").Succeeded);
    }

    [Fact] // TM-88
    public void FieldKey_pattern_is_a_full_string_match()
    {
        Assert.Equal([("fields[0].fieldKey", "INVALID_FORMAT")], Errors(Parse(WithRawMember("fieldKey", "\"abc\\n\""))));
        Assert.Equal([("fields[0].fieldKey", "INVALID_FORMAT")], Errors(Parse(WithRawMember("fieldKey", "\"Abc\""))));
        Assert.Equal([("fields[0].fieldKey", "INVALID_FORMAT")], Errors(Parse(WithRawMember("fieldKey", "\"1a\""))));
        Assert.True(Parse(WithRawMember("fieldKey", "\"a_1\"")).Succeeded);
    }

    [Fact] // TM-09
    public void HelpText_null_absent_empty_and_whitespace()
    {
        Assert.Equal([("fields[0].helpText", "INVALID")], Errors(Parse(WithRawMember("helpText", "null"))));
        Assert.Null(Parse(Field()).Fields.Single().Field.HelpText);
        foreach (var raw in new[] { "\"\"", "\"   \"", "\"\\u3000\"" })
        {
            var field = Parse(WithRawMember("helpText", raw)).Fields.Single();
            Assert.Equal("", field.Field.HelpText);
            Assert.Contains("\"helpText\":\"\"", field.CanonicalFieldJson, StringComparison.Ordinal);
        }
    }

    [Fact] // TM-06 (selection; the full bound corpus is T01-T03's fixture set)
    public void Numeric_and_item_count_bounds_at_and_past_the_limit()
    {
        Assert.True(Parse(WithRawMember("position", "99")).Succeeded);
        Assert.Equal([("fields[0].position", "OUT_OF_RANGE")], Errors(Parse(WithRawMember("position", "100"))));
        Assert.Equal([("fields[0].position", "OUT_OF_RANGE")], Errors(Parse(WithRawMember("position", "-1"))));
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.File, "maxFiles", "10")).Succeeded);
        Assert.Equal([("fields[0].config.maxFiles", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.File, "maxFiles", "11"))));
        Assert.Equal([("fields[0].config.allowedMime", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.File, "allowedMime", "[]"))));
        Assert.Equal([("fields[0].config.allowedMime", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.File, "allowedMime", "[" + string.Join(',', Enumerable.Repeat("\"text/csv\"", 7)) + "]"))));
        Assert.Equal([("fields[0].config.allowedMime[0]", "INVALID")], Errors(Parse(WithRawConfigMember(RequirementFieldType.File, "allowedMime", "[\"image/gif\"]"))));
        Assert.Equal([("fields[0].config.options", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.SingleChoice, "options", "[]"))));
        var many = "[" + string.Join(',', Enumerable.Range(0, 101).Select(static i => $"{{\"value\":\"v{i}\",\"label\":\"l{i}\"}}")) + "]";
        Assert.Equal([("fields[0].config.options", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.SingleChoice, "options", many))));
        Assert.Equal([("fields[0].config.maxLength", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.ShortText, "maxLength", "201"))));
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.LongText, "maxLength", "5000")).Succeeded);
        Assert.Equal([("fields[0].config.scale", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.Number, "scale", "7"))));
    }
}
