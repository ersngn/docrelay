using System.Collections.Concurrent;
using System.Text;
using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>T01 TM rows for the frozen version 1 stored readers and concurrency (I-8, I-11, I-13).</summary>
public sealed class RequirementFieldStoredReaderTests
{
    private const string ShortText = """{"schemaVersion":1,"minLength":0,"maxLength":200}""";

    private static StoredRequirementFieldColumns Row(string label = "L", string type = "short_text", int version = 1, string config = ShortText) =>
        new("k", label, null, true, 0, type, version, config);

    [Fact] // TM-24 (in-memory half; the disposable-table half is T01-T03)
    public void Every_successful_canonical_config_reads_back_identically()
    {
        foreach (var type in Enum.GetValues<RequirementFieldType>())
        {
            var field = Parse(Field(type)).Fields.Single();
            var read = Codec.ReadStoredConfig(field.TypeWireValue, field.ConfigVersion, field.CanonicalConfigJson);
            Assert.Equal(StoredConfigFault.None, read.Fault);
            Assert.Equal(field.CanonicalConfigJson, read.CanonicalConfigJson);
        }

        var number = Parse("""[{"fieldKey":"n","label":"N","isRequired":true,"position":0,"type":"number","config":{"schemaVersion":1,"min":-0.000001,"max":999999999.999999,"scale":6}}]""").Fields.Single();
        Assert.Equal(number.CanonicalConfigJson, Codec.ReadStoredConfig("number", 1, number.CanonicalConfigJson).CanonicalConfigJson);
    }

    [Theory] // TM-25, TM-89
    [InlineData("short_text", 1, """{"schemaVersion":2,"minLength":0,"maxLength":200}""", StoredConfigFault.UnknownVersion)]
    [InlineData("short_text", 2, ShortText, StoredConfigFault.UnknownVersion)]
    [InlineData("short_text", 1, "{}", StoredConfigFault.Empty)]
    [InlineData("short_text", 1, """{"schemaVersion":1,"minLength":0,"maxLength":200,"x":1}""", StoredConfigFault.Malformed)]
    [InlineData("text", 1, ShortText, StoredConfigFault.UnknownType)]
    [InlineData("short_text", 1, """{"schemaVersion":1,"options":[{"value":"a","label":"b"}]}""", StoredConfigFault.TypeMismatch)] // TM-75
    [InlineData("short_text", 1, """{"schemaVersion":1,"minLength":0,"maxLength":201}""", StoredConfigFault.TypeMismatch)] // TM-52
    [InlineData("date", 1, """{"schemaVersion":1,"minLength":0,"maxLength":200}""", StoredConfigFault.Malformed)] // valid for two others
    [InlineData("short_text", 1, """{"schemaVersion":1,"minLength":0,"minLength":0,"maxLength":200}""", StoredConfigFault.Malformed)]
    public void Stored_config_faults_follow_the_precedence(string type, int version, string json, StoredConfigFault fault)
    {
        var outcome = Codec.ReadStoredConfig(type, version, json);
        Assert.Equal(fault, outcome.Fault);
        Assert.Null(outcome.Config);
        Assert.Null(outcome.CanonicalConfigJson);
    }

    [Fact] // TM-52
    public void The_same_config_is_readable_under_its_own_type() =>
        Assert.Equal(StoredConfigFault.None, Codec.ReadStoredConfig("long_text", 1, """{"schemaVersion":1,"minLength":0,"maxLength":201}""").Fault);

    [Fact] // TM-26
    public void Version_1_data_that_breaks_todays_write_rules_stays_readable()
    {
        var nfdAndControl = Codec.ReadStoredConfig("single_choice", 1, """{"schemaVersion":1,"options":[{"value":"a","label":"é"},{"value":"b","label":"é"},{"value":"c","label":"x\u0001\r"}]}""");
        Assert.Equal(StoredConfigFault.None, nfdAndControl.Fault);
        Assert.Equal("{\"schemaVersion\":1,\"options\":[{\"value\":\"a\",\"label\":\"e\u0301\"},{\"value\":\"b\",\"label\":\"e\u0301\"},{\"value\":\"c\",\"label\":\"x\\u0001\\r\"}]}", nfdAndControl.CanonicalConfigJson); // no NFC on read; TM-84 escaping

        var sixteenDigits = Codec.ReadStoredConfig("number", 1, """{"schemaVersion":1,"min":1234567890.123456,"scale":6}""");
        Assert.Equal(StoredConfigFault.None, sixteenDigits.Fault);
        Assert.Equal(1234567890.123456m, Assert.IsType<NumberFieldConfig>(sixteenDigits.Config).Min);
    }

    [Theory] // TM-76
    [InlineData("""{"schemaVersion":1,"min":1e400,"scale":0}""")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":1,")]
    [InlineData("""{"schemaVersion":1,"min":0.10000000000000000000000000000001,"scale":0}""")]
    [InlineData("""{"schemaVersion":1,"min":"\u0000","scale":0}""")]
    [InlineData("null")]
    public void Stored_reader_corpus_faults_and_never_throws(string json) =>
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("number", 1, json).Fault);

    [Fact] // TM-76
    public void Stored_reader_survives_depth_and_size_attacks()
    {
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("number", 1, new string('[', 10_000) + new string(']', 10_000)).Fault);
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredConfig("number", 1, "{\"x\":\"" + new string('a', 1024 * 1024) + "\"}").Fault);
    }

    [Fact] // TM-91, precedence 4
    public void Column_bounds_are_checked_before_the_config()
    {
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredField(Row(label: new string('a', 161))).Fault);
        Assert.Equal(StoredConfigFault.Empty, Codec.ReadStoredField(Row(label: new string('a', 161), config: "{}")).Fault);
        Assert.Equal(StoredConfigFault.UnknownType, Codec.ReadStoredField(Row(label: new string('a', 161), type: "x")).Fault);
        var ok = Codec.ReadStoredField(Row());
        Assert.Equal(StoredConfigFault.None, ok.Fault);
        Assert.Equal("""{"fieldKey":"k","label":"L","isRequired":true,"position":0,"type":"short_text","config":{"schemaVersion":1,"minLength":0,"maxLength":200}}""", ok.CanonicalFieldJson);
    }

    [Fact] // TM-89, TM-90 (list)
    public void Stored_field_list_versions_and_limits()
    {
        var fields = Parse(Field(RequirementFieldType.Date, 0), Field(RequirementFieldType.Number, 1)).Fields;
        var list = "[" + string.Join(',', fields.Select(static f => f.CanonicalFieldJson)) + "]";
        var read = Codec.ReadStoredFieldList(list, 1);
        Assert.Equal(StoredConfigFault.None, read.Fault);
        Assert.Equal(fields.Select(static f => f.CanonicalFieldJson), read.Fields.Select(static f => f.CanonicalFieldJson));

        Assert.Equal(StoredConfigFault.UnknownVersion, Codec.ReadStoredFieldList(list, 2).Fault);
        Assert.Equal(StoredConfigFault.UnknownVersion, Codec.ReadStoredFieldList(list.Replace("\"schemaVersion\":1", "\"schemaVersion\":3", StringComparison.Ordinal), 1).Fault);
        Assert.Empty(Codec.ReadStoredFieldList("[1]", 1).Fields);
        Assert.Equal(StoredConfigFault.Malformed, Codec.ReadStoredFieldList("[" + new string(' ', 16 * 1024 * 1024) + "]", 1).Fault);
    }

    [Fact] // TM-90
    public void A_maximal_canonical_snapshot_is_readable()
    {
        static string E(int count) => string.Concat(Enumerable.Repeat("\U0001F600", count)); // 4-byte UTF-8 scalars
        var options = string.Join(',', Enumerable.Range(0, 100).Select(i => $"{{\"value\":\"{i:D2}{E(78)}\",\"label\":\"{i:D3}{E(157)}\"}}"));
        var fields = Enumerable.Range(0, 100).Select(i =>
            $"{{\"fieldKey\":\"k{i:D2}{new string('a', 77)}\",\"label\":\"{E(160)}\",\"helpText\":\"{E(2000)}\",\"isRequired\":true,\"position\":{i % 100},\"type\":\"single_choice\",\"config\":{{\"schemaVersion\":1,\"options\":[{options}]}}}}");
        var snapshot = "[" + string.Join(',', fields) + "]";
        Assert.InRange(Encoding.UTF8.GetByteCount(snapshot), 10 * 1024 * 1024, 16 * 1024 * 1024);

        var read = Codec.ReadStoredFieldList(snapshot, 1);
        Assert.Equal(StoredConfigFault.None, read.Fault);
        Assert.Equal(100, read.Fields.Length);
    }

    [Fact] // TM-36, TM-64
    public void Concurrent_parses_are_identical_and_outcomes_survive_the_call()
    {
        var json = new System.Text.Json.Nodes.JsonArray([.. Enum.GetValues<RequirementFieldType>().Select(static (t, i) => (System.Text.Json.Nodes.JsonNode)Field(t, i))]).ToJsonString();
        var first = Parse(json);
        var expected = first.Fields.Select(static f => f.CanonicalFieldJson).ToArray();

        var results = new ConcurrentBag<string[]>();
        Parallel.For(0, 1000, _ => results.Add([.. Parse(json).Fields.Select(static f => f.CanonicalFieldJson)]));

        Assert.All(results, r => Assert.Equal(expected, r));
        Assert.Equal(expected, first.Fields.Select(static f => f.CanonicalFieldJson));
        Assert.Equal("Label", first.Fields[0].Field.Label);
    }

    [Fact] // TM-37
    public void ToString_prints_no_text()
    {
        const string secret = "zz_secret_zz";
        var outcome = Parse(WithRawMember("label", $"\"{secret}\""));
        var field = outcome.Fields.Single();
        var choice = Parse(WithRawConfigMember(RequirementFieldType.SingleChoice, "options", $"[{{\"value\":\"{secret}\",\"label\":\"{secret}\"}}]")).Fields.Single();
        object[] values =
        [
            outcome, field, field.Field, field.Field.Config, choice.Field.Config, Assert.IsType<SingleChoiceFieldConfig>(choice.Field.Config).Options[0],
            Row(label: secret), Codec.ReadStoredField(Row(label: secret)),
            Codec.ReadStoredConfig("short_text", 1, ShortText), Codec.ReadStoredFieldList("[]", 1),
        ];
        Assert.All(values, v => Assert.DoesNotContain(secret, v.ToString(), StringComparison.Ordinal));
    }
}
