using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T01-T03 (architect review MAJOR-1, A4): the canonical writer's escaping, pinned as exact literals independent of any
/// reference implementation (T01 design §8). Controls cannot come from ParseList output (C-6), so they are given through
/// the stored readers, which carry historical version 1 data. LF, TAB and CR are named escapes; every other U+0001..U+001F
/// is \u00xx with lowercase hex; DEL (U+007F) and C1 (U+0080..U+009F) are written raw; quote and backslash are escaped.
/// </summary>
public sealed class RequirementFieldEscapeOracleTests
{
    public static TheoryData<int, string> ControlEscapes()
    {
        var data = new TheoryData<int, string>();
        for (var c = 0x01; c <= 0x1F; c++)
        {
            data.Add(c, c switch { 0x0A => "\\n", 0x09 => "\\t", 0x0D => "\\r", _ => $"\\u00{c:x2}" });
        }

        for (var c = 0x7F; c <= 0x9F; c++)
        {
            data.Add(c, ((char)c).ToString());
        }

        data.Add('"', "\\\"");
        data.Add('\\', "\\\\");
        return data;
    }

    [Theory]
    [MemberData(nameof(ControlEscapes))]
    public void Each_character_is_written_exactly(int code, string expected)
    {
        var label = "a" + (char)code + "b";
        var json = "{\"schemaVersion\":1,\"options\":[{\"value\":\"v\",\"label\":" + System.Text.Json.JsonSerializer.Serialize(label) + "}]}";
        var outcome = Codec.ReadStoredConfig("single_choice", 1, json);
        Assert.Equal(StoredConfigFault.None, outcome.Fault);
        Assert.Equal("{\"schemaVersion\":1,\"options\":[{\"value\":\"v\",\"label\":\"a" + expected + "b\"}]}", outcome.CanonicalConfigJson);
    }

    [Fact]
    public void Supplementary_and_line_separators_are_written_raw()
    {
        var label = "\U0001F600\u2028\u2029e\u0301";
        var json = "{\"schemaVersion\":1,\"options\":[{\"value\":\"v\",\"label\":" + System.Text.Json.JsonSerializer.Serialize(label) + "}]}";
        Assert.Equal("{\"schemaVersion\":1,\"options\":[{\"value\":\"v\",\"label\":\"" + label + "\"}]}", Codec.ReadStoredConfig("single_choice", 1, json).CanonicalConfigJson);
    }
}
