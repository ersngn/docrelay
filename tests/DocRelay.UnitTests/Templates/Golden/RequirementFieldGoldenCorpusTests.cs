using System.Text;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates.Golden;

/// <summary>
/// T01-T03 permanent golden-corpus tests (owner decision D, 2026-12-12; they replace the retired DT-1/DT-2 differential
/// tests and the frozen reference copy). The expected values in tests/contracts/requirement-fields/golden were generated
/// from the frozen reference of the merged codec (main 9e4f85c), never from the production candidate. Every case of the
/// original DT-1 corpus is kept: per case, the production outcome must equal the stored readable outcome and the digest
/// over every cap/prefix combination (success, truncation, every problem in order, every canonical byte). The group's
/// input digest and case count are checked first, so a drift in a contract file or in the seeded generator fails loudly.
/// Equivalence is claimed for this finite corpus only.
/// </summary>
public sealed class RequirementFieldGoldenCorpusTests
{
    public static TheoryData<string> GroupNames() => [.. Golden.Groups];

    [Theory]
    [MemberData(nameof(GroupNames))]
    public void Production_outcomes_equal_the_reference_golden_corpus(string group)
    {
        var (header, lines) = Load(group);
        var cases = Golden.Cases(group).ToList();
        Assert.Equal(Golden.Format, header["format"]!.GetValue<int>());
        Assert.Equal(RequirementFieldCorpus.Seed, header["seed"]!.GetValue<int>());
        Assert.Contains("9e4f85ccca3c9e4e1877406cc6a135a001b05f75", header["reference"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(header["cases"]!.GetValue<int>(), lines.Count); // no case silently removed from the files
        Assert.Equal(header["cases"]!.GetValue<int>(), cases.Count);
        Assert.True(header["inputs"]!.GetValue<string>() == Golden.InputDigest(cases), $"{group}: the generated inputs differ from the golden inputs (contract file or generator drift)");

        var full = Golden.FullText(group);
        for (var i = 0; i < cases.Count; i++)
        {
            var c = cases[i];
            var expected = lines[i];
            Assert.Equal(expected["id"]!.GetValue<string>(), c.Id);
            Assert.Equal(expected["all"]?.GetValue<bool>() ?? true, c.AllCombinations);
            var bytes = Encoding.UTF8.GetBytes(c.Input);
            GoldenView P(int cap, string prefix) => GoldenView.Of(Codec.ParseList(bytes, prefix, cap));
            var (shownCap, shownPrefix) = Golden.Shown(c.AllCombinations);
            var shown = P(shownCap, shownPrefix).ToClear(full).ToJsonString();
            Assert.True(shown == expected["o"]!.ToJsonString(), $"{group} case {c.Id} (cap {shownCap}, prefix '{shownPrefix}'):\nexpected {expected["o"]!.ToJsonString()}\nactual   {shown}");
            Assert.True(Golden.CombinedDigest(P, c.AllCombinations) == expected["d"]!.GetValue<string>(), $"{group} case {c.Id}: an outcome differs in some cap/prefix combination or in canonical bytes");
        }
    }

    [Fact] // DT-2 replacement: the stored readers' canonical output equals the reference writer's output, stored as golden text
    public void Stored_reader_output_equals_the_reference_golden_text()
    {
        var golden = JsonNode.Parse(File.ReadAllText(Path.Combine(Golden.Directory(), "golden-stored-readers.json")))!;
        Assert.Contains("9e4f85ccca3c9e4e1877406cc6a135a001b05f75", golden["reference"]!.GetValue<string>(), StringComparison.Ordinal);
        var row = golden["row"]!;
        var configs = golden["configs"]!.AsArray();
        Assert.Equal(8, configs.Count);
        foreach (var entry in configs)
        {
            var type = entry!["type"]!.GetValue<string>();
            var stored = entry["stored"]!.GetValue<string>();
            var read = Codec.ReadStoredConfig(type, 1, stored);
            Assert.Equal(StoredConfigFault.None, read.Fault);
            Assert.Equal(entry["config"]!.GetValue<string>(), read.CanonicalConfigJson);

            var field = Codec.ReadStoredField(new StoredRequirementFieldColumns(row["fieldKey"]!.GetValue<string>(), row["label"]!.GetValue<string>(),
                row["helpText"]!.GetValue<string>(), row["isRequired"]!.GetValue<bool>(), row["position"]!.GetValue<int>(), type, row["configVersion"]!.GetValue<int>(), stored));
            Assert.Equal(StoredConfigFault.None, field.Fault);
            Assert.Equal(entry["field"]!.GetValue<string>(), field.CanonicalFieldJson);
        }

        var list = Codec.ReadStoredFieldList(golden["snapshot"]!.GetValue<string>(), 1);
        Assert.Equal(StoredConfigFault.None, list.Fault);
        Assert.Equal(golden["snapshotFields"]!.AsArray().Select(static f => f!.GetValue<string>()), list.Fields.Select(static f => f.CanonicalFieldJson));
    }

    private static (JsonObject Header, List<JsonNode> Lines) Load(string group)
    {
        var first = Path.Combine(Golden.Directory(), Golden.FileName(group, 1, 1));
        var parts = File.Exists(first) ? 1 : Directory.GetFiles(Golden.Directory(), $"golden-{group}-*.jsonl").Count(static f => !f.Contains("-inputs", StringComparison.Ordinal));
        Assert.True(parts >= 1, $"no golden file for {group}");
        JsonObject? header = null;
        var lines = new List<JsonNode>();
        for (var part = 1; part <= parts; part++)
        {
            var text = File.ReadAllLines(Path.Combine(Golden.Directory(), Golden.FileName(group, part, parts)));
            var h = JsonNode.Parse(text[0])!.AsObject();
            Assert.Equal(group, h["group"]!.GetValue<string>());
            Assert.Equal(part, h["part"]!.GetValue<int>());
            Assert.Equal(parts, h["parts"]!.GetValue<int>());
            header ??= h;
            lines.AddRange(text.Skip(1).Where(static l => l.Length > 0).Select(static l => JsonNode.Parse(l)!));
        }

        return (header!, lines);
    }
}
