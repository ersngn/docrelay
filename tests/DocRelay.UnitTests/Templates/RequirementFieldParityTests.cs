using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T01-T03 cross-engine parity (TM-21, TM-48, TM-51): tests/contracts/requirement-fields/parity.json holds deterministic
/// text and number cases with the verdict of the UI rules as computed on Node (packages/ui/scripts; a Node test proves the
/// committed file equals a fresh computation). Here every case goes through the production codec's ParseList with the
/// text written entirely as \u escapes (so unpaired surrogates reach the codec), and must give the same verdict:
/// the same canonical text, or the same first error code. Parity is shown for this finite corpus only.
/// </summary>
public sealed class RequirementFieldParityTests
{
    private static readonly JsonObject Parity = Load();

    [Fact]
    public void The_corpus_is_substantial_and_records_the_node_runtime()
    {
        Assert.True(Parity["text"]!.AsArray().Count >= 1500);
        Assert.True(Parity["numbers"]!.AsArray().Count >= 300);
        Assert.False(string.IsNullOrEmpty(Parity["runtime"]!["unicode"]!.GetValue<string>()));
    }

    [Fact]
    public void Text_cases_give_the_same_verdict_on_the_server()
    {
        var mismatches = new List<string>();
        foreach (var c in Parity["text"]!.AsArray())
        {
            var member = c!["member"]!.GetValue<string>();
            var units = c["units"]!.AsArray().Select(static u => (char)u!.GetValue<int>()).ToArray();
            var escaped = string.Concat(units.Select(static u => $"\\u{(int)u:x4}"));
            var (path, json) = Field(member, escaped);
            var outcome = Codec.ParseList(Encoding.UTF8.GetBytes(json), "fields", 10);
            var expected = c["ui"]!;
            var actual = Verdict(outcome, path, member);
            if (actual != Expected(expected))
            {
                mismatches.Add($"{c["id"]} {member}: ui {Expected(expected)} server {actual}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(20)) + $"\nruntime {RuntimeInformation.FrameworkDescription}");
    }

    [Fact]
    public void Number_tokens_give_the_same_verdict_and_canonical_decimal_on_the_server()
    {
        var mismatches = new List<string>();
        foreach (var c in Parity["numbers"]!.AsArray())
        {
            var token = c!["token"]!.GetValue<string>();
            var ui = c["ui"]!;
            // Scale = the canonical fraction digits, so an accepted bound never trips the separate scale relation.
            var scale = ui["ok"]!.GetValue<bool>() && ui["canonical"]!.GetValue<string>().Split('.') is [_, var f] ? f.Length : ui["ok"]!.GetValue<bool>() ? 0 : 6;
            var json = "[{\"fieldKey\":\"n\",\"label\":\"N\",\"isRequired\":true,\"position\":0,\"type\":\"number\",\"config\":{\"schemaVersion\":1,\"min\":" + token + ",\"scale\":" + scale.ToString(CultureInfo.InvariantCulture) + "}}]";
            var outcome = Codec.ParseList(Encoding.UTF8.GetBytes(json), "fields", 10);
            string actual;
            if (outcome.Succeeded)
            {
                var min = JsonNode.Parse(outcome.Fields[0].CanonicalConfigJson)!["min"]!;
                actual = "ok:" + min.ToJsonString();
                var exact = Assert.IsType<NumberFieldConfig>(outcome.Fields[0].Field.Config).Min!.Value;
                Assert.Equal(decimal.Parse(min.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture), exact);
            }
            else
            {
                actual = "error:" + string.Join(",", outcome.Problems.Where(static p => p.Path == "fields[0].config.min").Select(static p => p.Code));
            }

            // ui.json is the JSON text the editor sends; the server's canonical text must be exactly that.
            var expected = ui["ok"]!.GetValue<bool>() ? "ok:" + ui["json"]!.GetValue<string>() : "error:" + ui["code"]!.GetValue<string>();
            if (actual != expected)
            {
                mismatches.Add($"{token}: ui {expected} server {actual}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(20)));
    }

    private static string Expected(JsonNode ui) =>
        ui["ok"]!.GetValue<bool>() ? "ok:" + JsonSerializer.Serialize(ui["canonical"]!.GetValue<string>()) : "error:" + ui["code"]!.GetValue<string>();

    private static string Verdict(RequirementFieldListOutcome outcome, string path, string member)
    {
        if (!outcome.Succeeded)
        {
            return "error:" + string.Join(",", outcome.Problems.Where(p => p.Path == path).Select(static p => p.Code));
        }

        var field = outcome.Fields[0].Field;
        var canonical = member switch
        {
            "label" => field.Label,
            "helpText" => field.HelpText!,
            "fieldKey" => field.FieldKey,
            "optionLabel" => ((SingleChoiceFieldConfig)field.Config).Options[0].Label,
            _ => ((SingleChoiceFieldConfig)field.Config).Options[0].Value,
        };
        return "ok:" + JsonSerializer.Serialize(canonical);
    }

    private static (string Path, string Json) Field(string member, string escaped)
    {
        string S(string m, string fallback) => m == member ? escaped : fallback;
        var json = "[{\"fieldKey\":\"" + S("fieldKey", "k") + "\",\"label\":\"" + S("label", "L") + "\"" +
            (member == "helpText" ? ",\"helpText\":\"" + escaped + "\"" : "") +
            ",\"isRequired\":true,\"position\":0,\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[{\"value\":\"" +
            S("optionValue", "v") + "\",\"label\":\"" + S("optionLabel", "O") + "\"}]}}]";
        var path = member switch
        {
            "optionLabel" => "fields[0].config.options[0].label",
            "optionValue" => "fields[0].config.options[0].value",
            _ => $"fields[0].{member}",
        };
        return (path, json);
    }

    private static JsonObject Load()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "contracts", "requirement-fields", "parity.json")))!.AsObject();
    }
}
