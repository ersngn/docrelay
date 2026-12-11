using System.Text;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;

namespace DocRelay.UnitTests.Templates;

/// <summary>Synthetic requirement-field inputs (T01). No real data.</summary>
internal static class RequirementFieldTestData
{
    internal static readonly RequirementFieldCodec Codec = new();

    internal static JsonObject Config(RequirementFieldType type) => type switch
    {
        RequirementFieldType.File => new JsonObject { ["schemaVersion"] = 1, ["maxFiles"] = 1, ["maxBytes"] = 1000, ["allowedMime"] = new JsonArray("application/pdf") },
        RequirementFieldType.ShortText => new JsonObject { ["schemaVersion"] = 1, ["minLength"] = 0, ["maxLength"] = 200 },
        RequirementFieldType.LongText => new JsonObject { ["schemaVersion"] = 1, ["minLength"] = 0, ["maxLength"] = 5000 },
        RequirementFieldType.Number => new JsonObject { ["schemaVersion"] = 1, ["scale"] = 0 },
        RequirementFieldType.Date => new JsonObject { ["schemaVersion"] = 1 },
        _ => new JsonObject { ["schemaVersion"] = 1, ["options"] = new JsonArray(new JsonObject { ["value"] = "yes", ["label"] = "Yes" }) },
    };

    internal static string Wire(RequirementFieldType type) => type switch
    {
        RequirementFieldType.File => "file",
        RequirementFieldType.ShortText => "short_text",
        RequirementFieldType.LongText => "long_text",
        RequirementFieldType.Number => "number",
        RequirementFieldType.Date => "date",
        _ => "single_choice",
    };

    internal static JsonObject Field(RequirementFieldType type = RequirementFieldType.ShortText, int position = 0) => new()
    {
        ["fieldKey"] = $"field_{position}",
        ["label"] = "Label",
        ["isRequired"] = true,
        ["position"] = position,
        ["type"] = Wire(type),
        ["config"] = Config(type),
    };

    internal static RequirementFieldListOutcome Parse(string json, int maxProblems = 10) =>
        Codec.ParseList(Encoding.UTF8.GetBytes(json), "fields", maxProblems);

    internal static RequirementFieldListOutcome Parse(params JsonObject[] fields) => Parse(new JsonArray([.. fields.Select(static f => f.DeepClone())]).ToJsonString());

    /// <summary>One field whose raw JSON text for <paramref name="member"/> of the config is replaced verbatim.</summary>
    internal static string WithRawConfigMember(RequirementFieldType type, string member, string rawValue)
    {
        var field = Field(type);
        field["config"]!.AsObject()[member] = "__RAW__";
        return "[" + field.ToJsonString().Replace("\"__RAW__\"", rawValue, StringComparison.Ordinal) + "]";
    }

    internal static string WithRawMember(string member, string rawValue)
    {
        var field = Field();
        field[member] = "__RAW__";
        return "[" + field.ToJsonString().Replace("\"__RAW__\"", rawValue, StringComparison.Ordinal) + "]";
    }

    internal static (string Path, string Code)[] Errors(RequirementFieldListOutcome outcome) =>
        [.. outcome.Problems.Select(static p => (p.Path, p.Code))];
}
