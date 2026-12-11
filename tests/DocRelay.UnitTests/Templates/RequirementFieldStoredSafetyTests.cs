using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// Owner final review §3: storage safety of the frozen version 1 readers. NUL and unpaired surrogates are
/// storage-incompatible (ADR-020 "never subject to fallback") and must fault as <c>Malformed</c> without content, while
/// historical version 1 write-policy cases stay readable.
/// </summary>
public sealed class RequirementFieldStoredSafetyTests
{
    private const string ShortText = """{"schemaVersion":1,"minLength":0,"maxLength":200}""";

    private static StoredRequirementFieldColumns Row(string fieldKey = "k", string label = "L", string? helpText = null) =>
        new(fieldKey, label, helpText, true, 0, "short_text", 1, ShortText);

    private static void AssertFaultWithoutContent(StoredRequirementConfigOutcome outcome)
    {
        Assert.Equal(StoredConfigFault.Malformed, outcome.Fault);
        Assert.Null(outcome.Config);
        Assert.Null(outcome.CanonicalConfigJson);
    }

    private static void AssertFaultWithoutContent(StoredRequirementFieldOutcome outcome)
    {
        Assert.Equal(StoredConfigFault.Malformed, outcome.Fault);
        Assert.Null(outcome.Field);
        Assert.Null(outcome.CanonicalFieldJson);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"options":[{"value":"a","label":"x\u0000y"}]}""")]
    [InlineData("""{"schemaVersion":1,"options":[{"value":"a\u0000","label":"L"}]}""")]
    public void Stored_config_with_escaped_nul_is_malformed(string json) =>
        AssertFaultWithoutContent(Codec.ReadStoredConfig("single_choice", 1, json));

    [Fact]
    public void Stored_config_with_unpaired_surrogate_string_is_malformed() =>
        AssertFaultWithoutContent(Codec.ReadStoredConfig("single_choice", 1, "{\"schemaVersion\":1,\"options\":[{\"value\":\"a\",\"label\":\"x\ud800\"}]}"));

    [Theory]
    [InlineData("k\0", "L", null)]
    [InlineData("k", "L\0", null)]
    [InlineData("k", "L", "help\0")]
    public void Stored_field_with_nul_or_unpaired_surrogate_column_is_malformed(string fieldKey, string label, string? helpText) =>
        AssertFaultWithoutContent(Codec.ReadStoredField(Row(fieldKey, label, helpText)));

    [Fact] // built at run time: xUnit theory serialization replaces lone surrogates with U+FFFD
    public void Stored_field_with_unpaired_surrogate_column_is_malformed()
    {
        var high = ((char)0xD800).ToString();
        var low = ((char)0xDC00).ToString();
        AssertFaultWithoutContent(Codec.ReadStoredField(Row(label: "L" + high)));
        AssertFaultWithoutContent(Codec.ReadStoredField(Row(helpText: low + "help")));
        AssertFaultWithoutContent(Codec.ReadStoredField(Row(label: high + "x")));
        AssertFaultWithoutContent(Codec.ReadStoredField(Row(label: low + high)));
    }

    [Fact]
    public void Stored_field_list_with_escaped_nul_faults_as_a_whole()
    {
        const string list = """[{"fieldKey":"k","label":"a\u0000","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]""";
        var outcome = Codec.ReadStoredFieldList(list, 1);
        Assert.Equal(StoredConfigFault.Malformed, outcome.Fault);
        Assert.Empty(outcome.Fields);
    }

    [Fact] // focused review R1, Minor-2, Nit-1
    public void Nul_in_dates_mime_and_wrong_type_configs_is_malformed_never_repaired()
    {
        AssertFaultWithoutContent(Codec.ReadStoredConfig("date", 1, """{"schemaVersion":1,"min":"2026-01-01\u0000"}"""));
        AssertFaultWithoutContent(Codec.ReadStoredConfig("file", 1, """{"schemaVersion":1,"min":"2026-01-01\u0000"}"""));
        AssertFaultWithoutContent(Codec.ReadStoredConfig("file", 1, """{"schemaVersion":1,"maxFiles":1,"maxBytes":1,"allowedMime":["application/pdf\u0000"]}"""));
        AssertFaultWithoutContent(Codec.ReadStoredConfig("short_text", 1, """{"schemaVersion":1,"options":[{"value":"a","label":"x\u0000"}]}"""));
        Assert.Equal(StoredConfigFault.TypeMismatch, Codec.ReadStoredConfig("short_text", 1, """{"schemaVersion":1,"options":[{"value":"a","label":"x"}]}""").Fault);
        Assert.Equal(StoredConfigFault.UnknownType, Codec.ReadStoredConfig("date\0", 1, """{"schemaVersion":1}""").Fault);
        AssertFaultWithoutContent(Codec.ReadStoredConfig("single_choice", 1, """{"schemaVersion":1,"options":[{"value":"a","label":"x\ud800"}]}"""));
    }

    [Theory] // focused review Minor-1: list elements keep the §6 precedence for NUL and escaped unpaired surrogates alike
    [InlineData("text", "{\"schemaVersion\":1}", StoredConfigFault.UnknownType)]
    [InlineData("date", "{}", StoredConfigFault.Empty)]
    [InlineData("date", "{\"schemaVersion\":1}", StoredConfigFault.Malformed)]
    public void Stored_list_element_precedence_is_the_same_for_nul_and_surrogates(string type, string config, StoredConfigFault fault)
    {
        foreach (var bad in new[] { "\\u0000", "\\ud800" })
        {
            var list = $"[{{\"fieldKey\":\"k\",\"label\":\"a{bad}\",\"isRequired\":true,\"position\":0,\"type\":\"{type}\",\"config\":{config}}}]";
            Assert.Equal(fault, Codec.ReadStoredFieldList(list, 1).Fault);
        }
    }

    [Fact]
    public void Precedence_is_preserved_for_storage_faults()
    {
        // A column NUL is a column-bound fault (precedence 4): UnknownVersion, UnknownType and Empty still come first.
        Assert.Equal(StoredConfigFault.UnknownVersion, Codec.ReadStoredField(new("k", "L\0", null, true, 0, "short_text", 2, ShortText)).Fault);
        Assert.Equal(StoredConfigFault.UnknownType, Codec.ReadStoredField(new("k", "L\0", null, true, 0, "text", 1, ShortText)).Fault);
        Assert.Equal(StoredConfigFault.Empty, Codec.ReadStoredField(new("k", "L\0", null, true, 0, "short_text", 1, "{}")).Fault);
    }

    [Fact]
    public void Historical_storage_compatible_cases_stay_readable()
    {
        // Escaped controls other than NUL, NFD text, duplicate values and labels, a 16-digit bound, a valid surrogate pair.
        var config = Codec.ReadStoredConfig("single_choice", 1,
            """{"schemaVersion":1,"options":[{"value":"a","label":"e\u0301"},{"value":"a","label":"e\u0301"},{"value":"c","label":"x\u0001\r\t\u001f"},{"value":"d","label":"\ud83d\ude00"}]}""");
        Assert.Equal(StoredConfigFault.None, config.Fault);
        Assert.Equal(StoredConfigFault.None, Codec.ReadStoredConfig("number", 1, """{"schemaVersion":1,"min":1234567890.123456,"scale":6}""").Fault);
        var field = Codec.ReadStoredField(Row(label: "x\u0001\u2028\U0001F600", helpText: "a\rb"));
        Assert.Equal(StoredConfigFault.None, field.Fault);
        Assert.Contains("\"label\":\"x\\u0001\u2028\U0001F600\"", field.CanonicalFieldJson, StringComparison.Ordinal);
    }
}
