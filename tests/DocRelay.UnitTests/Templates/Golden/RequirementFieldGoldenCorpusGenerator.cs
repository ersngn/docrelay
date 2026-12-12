using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.UnitTests.Templates.Reference;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates.Golden;

/// <summary>
/// T01-T03 golden-corpus GENERATOR (opt-in: set T01_GOLDEN_OUT to the output directory). It exists only while the frozen
/// reference copy (Reference/, copied from main 9e4f85c) exists and is removed with it. Every expected value is produced
/// by the reference, never by the production candidate. While generating it also performs the final
/// reference-versus-candidate comparison: every case, every cap/prefix combination, every outcome byte; any difference
/// fails before a file is written. Regenerating later means checking out the last commit that still contains this file
/// (recorded in the T01-T03 evidence) and running it there.
/// </summary>
public sealed class RequirementFieldGoldenCorpusGenerator
{
    private static readonly ReferenceCodec Reference = new();

    private static GoldenView View(ReferenceOutcome o) => new(
        o.Succeeded,
        o.Truncated,
        [.. o.Problems.Select(static p => new GoldenProblem(p.Class.ToString(), p.Path, p.Code))],
        [.. o.Fields.Select(static f => new GoldenField(f.TypeWireValue, f.ConfigVersion, f.CanonicalConfigJson, f.CanonicalFieldJson))]);

    [Fact]
    public void Generate_the_golden_corpus_from_the_frozen_reference()
    {
        var output = Environment.GetEnvironmentVariable("T01_GOLDEN_OUT");
        Assert.SkipUnless(output is { Length: > 0 }, "opt-in generator (set T01_GOLDEN_OUT)");
        Directory.CreateDirectory(output!);
        var provenance = new JsonObject
        {
            ["format"] = Golden.Format,
            ["reference"] = "frozen copy of the merged codec at main 9e4f85ccca3c9e4e1877406cc6a135a001b05f75 (tests/DocRelay.UnitTests/Templates/Reference)",
            ["generatedBy"] = "RequirementFieldGoldenCorpusGenerator (reference outputs only)",
            ["seed"] = RequirementFieldCorpus.Seed,
            ["caps"] = new JsonArray([.. RequirementFieldCorpus.Caps.Select(static c => (JsonNode)c)]),
            ["prefixes"] = new JsonArray([.. RequirementFieldCorpus.Prefixes.Select(static p => (JsonNode)p)]),
            ["digest"] = "first 32 hex digits of SHA-256 over UTF-16LE; 'd' covers every cap/prefix combination of the case (GoldenView.Encode); 'inputs' covers every input of the group in order",
        };
        var compared = 0;
        foreach (var group in Golden.Groups)
        {
            var cases = Golden.Cases(group).ToList();
            var lines = new List<string>();
            foreach (var c in cases)
            {
                var bytes = Encoding.UTF8.GetBytes(c.Input);
                GoldenView R(int cap, string prefix) => View(Reference.ParseList(bytes, prefix, cap));
                foreach (var (cap, prefix) in Golden.Combinations(c.AllCombinations))
                {
                    var expected = R(cap, prefix).Encode();
                    var actual = GoldenView.Of(Codec.ParseList(bytes, prefix, cap)).Encode();
                    Assert.True(string.Equals(expected, actual, StringComparison.Ordinal), $"{group} {c.Id} cap={cap} prefix='{prefix}': candidate differs from the reference");
                    compared++;
                }

                var (shownCap, shownPrefix) = Golden.Shown(c.AllCombinations);
                var line = new JsonObject { ["id"] = c.Id };
                if (!c.AllCombinations)
                {
                    line["all"] = false;
                }

                line["d"] = Golden.CombinedDigest(R, c.AllCombinations);
                line["o"] = R(shownCap, shownPrefix).ToClear(Golden.FullText(group));
                lines.Add(line.ToJsonString());
            }

            var parts = (lines.Count + Golden.CasesPerFile - 1) / Golden.CasesPerFile;
            for (var part = 1; part <= parts; part++)
            {
                var header = (JsonObject)provenance.DeepClone();
                header["group"] = group;
                header["fullText"] = Golden.FullText(group);
                header["cases"] = cases.Count;
                header["inputs"] = Golden.InputDigest(cases);
                header["part"] = part;
                header["parts"] = parts;
                var chunk = lines.Skip((part - 1) * Golden.CasesPerFile).Take(Golden.CasesPerFile);
                File.WriteAllText(Path.Combine(output!, Golden.FileName(group, part, parts)), header.ToJsonString() + "\n" + string.Join("\n", chunk) + "\n");
            }
        }

        // DT-2: the stored readers' canonical output is defined as the reference writer applied to the records they return.
        var labels = Enumerable.Range(1, 0x1F).Concat(Enumerable.Range(0x7F, 0x21)).Select(static c => "a" + (char)c + "b")
            .Concat(["\u2028\u2029", "\"\\", "\U0001F600", "e\u0301", "\uFEFF"]).ToArray();
        var options = string.Join(',', labels.Select((l, i) => "{\"value\":\"v" + i + "\",\"label\":" + System.Text.Json.JsonSerializer.Serialize(l) + "}"));
        var configs = new (string Type, string Json)[]
        {
            ("single_choice", "{\"schemaVersion\":1,\"options\":[" + options + "]}"),
            ("number", "{\"schemaVersion\":1,\"min\":1234567890.123456,\"max\":1.500,\"scale\":6}"),
            ("number", "{\"schemaVersion\":1,\"min\":-0.000001,\"max\":0,\"scale\":6}"),
            ("number", "{\"schemaVersion\":1,\"min\":1e2,\"max\":100.000,\"scale\":0}"),
            ("date", "{\"schemaVersion\":1,\"min\":\"0001-01-01\",\"max\":\"9999-12-31\"}"),
            ("file", "{\"schemaVersion\":1,\"maxFiles\":10,\"maxBytes\":25000000,\"allowedMime\":[\"text/csv\",\"application/pdf\"]}"),
            ("short_text", "{\"schemaVersion\":1,\"minLength\":0,\"maxLength\":200}"),
            ("long_text", "{\"schemaVersion\":1,\"minLength\":5,\"maxLength\":5000}"),
        };
        var entries = new JsonArray();
        foreach (var (type, json) in configs)
        {
            var read = Codec.ReadStoredConfig(type, 1, json);
            Assert.Equal(StoredConfigFault.None, read.Fault);
            var expectedConfig = ReferenceCanonicalJson.Config(read.Config!);
            Assert.Equal(expectedConfig, read.CanonicalConfigJson);

            var row = new StoredRequirementFieldColumns("k", "L\u0001\r", "h\u001f\n", true, 7, type, 1, json);
            var field = Codec.ReadStoredField(row);
            Assert.Equal(StoredConfigFault.None, field.Fault);
            var expectedField = ReferenceCanonicalJson.Field(field.Field!, ReferenceCanonicalJson.Config(field.Field!.Config));
            Assert.Equal(expectedField, field.CanonicalFieldJson);
            entries.Add(new JsonObject { ["type"] = type, ["stored"] = json, ["config"] = expectedConfig, ["field"] = expectedField });
            compared += 2;
        }

        var snapshot = "[" + string.Join(',', configs.Select((c, i) => "{\"fieldKey\":\"k" + i + "\",\"label\":\"L\\u0002\",\"isRequired\":true,\"position\":" + i + ",\"type\":\"" + c.Type + "\",\"config\":" + c.Json + "}")) + "]";
        var list = Codec.ReadStoredFieldList(snapshot, 1);
        Assert.Equal(StoredConfigFault.None, list.Fault);
        var expectedList = new JsonArray();
        foreach (var f in list.Fields)
        {
            var expected = ReferenceCanonicalJson.Field(f.Field!, ReferenceCanonicalJson.Config(f.Field!.Config));
            Assert.Equal(expected, f.CanonicalFieldJson);
            expectedList.Add(expected);
            compared++;
        }

        var stored = (JsonObject)provenance.DeepClone();
        stored["group"] = "stored-readers";
        stored["row"] = new JsonObject { ["fieldKey"] = "k", ["label"] = "L\u0001\r", ["helpText"] = "h\u001f\n", ["isRequired"] = true, ["position"] = 7, ["configVersion"] = 1 };
        stored["configs"] = entries;
        stored["snapshot"] = snapshot;
        stored["snapshotFields"] = expectedList;
        File.WriteAllText(Path.Combine(output!, "golden-stored-readers.json"), stored.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        Assert.True(compared > 200_000, $"{compared} comparisons");
    }
}
