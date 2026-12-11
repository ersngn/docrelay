using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>Security review M-1 / m-1: unpaired surrogate escapes in values and member names never throw (TM-59, TM-76).</summary>
public sealed class RequirementFieldSurrogateTests
{
    [Theory]
    [InlineData("""[{"type":"\ud800"}]""", "fields[0].type", "INVALID_FORMAT")]
    [InlineData("""[{"\udc00":1}]""", "fields[0]", "INVALID")]
    public void Unpaired_surrogates_in_type_or_member_names_are_400(string json, string path, string code)
    {
        var outcome = Parse(json);
        Assert.False(outcome.Succeeded);
        Assert.Contains((path, code), Errors(outcome));
    }

    [Fact]
    public void Unpaired_surrogate_member_names_in_config_and_option_are_400()
    {
        Assert.Equal([("fields[0].config", "INVALID")], Errors(Parse(WithRawConfigMember(RequirementFieldType.Date, "\\ud800", "1").Replace("\"\\\\ud800\"", "\"\\ud800\"", StringComparison.Ordinal))));
        var option = WithRawConfigMember(RequirementFieldType.SingleChoice, "options", """[{"value":"a","label":"b","\udc00":1}]""");
        Assert.Equal([("fields[0].config.options[0]", "INVALID")], Errors(Parse(option)));
    }

    [Fact]
    public void Stored_readers_map_surrogates_and_invalid_strings_to_malformed()
    {
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("file", 1, """{"schemaVersion":1,"\udc00":1}""").Fault);
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("single_choice", 1, """{"schemaVersion":1,"options":[{"value":"\ud800","label":"b"}]}""").Fault);
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("date", 1, "{\"schemaVersion\":1,\"min\":\"\ud800\"}").Fault);
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredFieldList("""[{"fieldKey":"\ud800","label":"L","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]""", 1).Fault);
    }
}

/// <summary>Code review m-2, m-4, m-5, m-6 follow-ups.</summary>
public sealed class RequirementFieldReviewFollowUpTests
{
    [Fact] // m-2: stored versions decided by value
    public void Stored_schema_version_lexemes_are_compared_by_value()
    {
        Assert.Equal(StoredConfigFault.None, Codec.ReadStoredConfig("date", 1, """{"schemaVersion":1.0}""").Fault);
        Assert.Equal(StoredConfigFault.None, Codec.ReadStoredConfig("date", 1, """{"schemaVersion":1e0}""").Fault);
        Assert.Equal(StoredConfigFault.UnknownVersion, Codec.ReadStoredConfig("date", 1, """{"schemaVersion":1.5}""").Fault);
        Assert.Equal(StoredConfigFault.None, Codec.ReadStoredFieldList("""[{"fieldKey":"a","label":"L","isRequired":true,"position":1.0,"type":"date","config":{"schemaVersion":1e0}}]""", 1).Fault);
    }

    [Fact] // m-4: the 1 MiB config limit on an otherwise valid config
    public void Stored_config_size_limit()
    {
        const string valid = """{"schemaVersion":1}""";
        var under = valid + new string(' ', (1024 * 1024) - valid.Length);
        Assert.Equal(StoredConfigFault.None, Codec.ReadStoredConfig("date", 1, under).Fault);
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("date", 1, under + " ").Fault);
    }

    private static System.Text.Json.Nodes.JsonObject Relation(int position)
    {
        var field = Field(RequirementFieldType.ShortText, position);
        field["config"]!["minLength"] = 10;
        field["config"]!["maxLength"] = 5;
        return field;
    }

    [Fact] // m-5: stage-2 cap, order and Truncated
    public void Rule_violations_are_capped_in_field_order()
    {
        var exact = Parse(Relation(0), Relation(1));
        Assert.Equal([("fields[0].config.maxLength", "OUT_OF_RANGE"), ("fields[1].config.maxLength", "OUT_OF_RANGE")], Errors(exact));
        Assert.False(exact.Truncated);

        var json = new System.Text.Json.Nodes.JsonArray(Relation(0), Relation(1)).ToJsonString();
        var capped = Parse(json, maxProblems: 1);
        Assert.Equal([("fields[0].config.maxLength", "OUT_OF_RANGE")], Errors(capped));
        Assert.True(capped.Truncated);

        var lastField = Parse(json, maxProblems: 2);
        Assert.Equal(2, lastField.Problems.Length);
        Assert.False(lastField.Truncated);

        var stage1Exact = Parse(WithRawMember("label", "\"\""), maxProblems: 1);
        Assert.False(stage1Exact.Truncated);
    }

    [Fact] // m-6: valid upper and lower bounds
    public void Valid_bounds_are_accepted()
    {
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.File, "maxFiles", "1")).Succeeded);
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.File, "maxBytes", "1")).Succeeded);
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.File, "maxBytes", "25000000")).Succeeded);
        Assert.Equal([("fields[0].config.maxBytes", "OUT_OF_RANGE")], Errors(Parse(WithRawConfigMember(RequirementFieldType.File, "maxBytes", "25000001"))));
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.File, "allowedMime",
            """["application/pdf","image/jpeg","image/png","application/vnd.openxmlformats-officedocument.wordprocessingml.document","application/vnd.openxmlformats-officedocument.spreadsheetml.sheet","text/csv"]""")).Succeeded);
        var hundred = "[" + string.Join(',', Enumerable.Range(0, 100).Select(static i => $"{{\"value\":\"v{i}\",\"label\":\"l{i}\"}}")) + "]";
        Assert.True(Parse(WithRawConfigMember(RequirementFieldType.SingleChoice, "options", hundred)).Succeeded);
        Assert.True(Parse(WithRawMember("label", "\"" + new string('a', 160) + "\"")).Succeeded);
        Assert.True(Parse(WithRawMember("position", "0")).Succeeded);
    }
}
