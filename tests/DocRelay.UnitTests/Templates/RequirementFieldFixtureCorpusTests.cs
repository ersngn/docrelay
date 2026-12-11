using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.Templates.Contracts.RequirementFields;
using static DocRelay.UnitTests.Templates.RequirementFieldTestData;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T01-T03: the shared fixture corpus (tests/contracts/requirement-fields/fixtures.json) through the actual production
/// <see cref="IRequirementFieldCodec"/>. The same file is run by the UI rules (packages/ui) and ajv (packages/api-types).
/// S and N fixtures are serialized from their parsed JSON (number tokens are kept verbatim by JsonNode); L fixtures are
/// given to the codec as their raw text. Canonical output is compared semantically and by member order (the exact
/// canonical text is pinned by the codec unit tests).
/// </summary>
public sealed class RequirementFieldFixtureCorpusTests
{
    private static readonly JsonObject Corpus = LoadCorpus();

    public static TheoryData<string> ServerFixtures()
    {
        var data = new TheoryData<string>();
        foreach (var f in Corpus["fixtures"]!.AsArray())
        {
            if (f!["surfaces"]!.AsArray().Any(static s => s!.GetValue<string>() == "server"))
            {
                data.Add(f["id"]!.GetValue<string>());
            }
        }

        return data;
    }

    [Fact]
    public void Every_fixture_runs_on_the_server_surface()
    {
        var all = Corpus["fixtures"]!.AsArray();
        Assert.Equal(all.Count, ServerFixtures().Count);
        Assert.True(all.Count >= 73);
    }

    [Theory]
    [MemberData(nameof(ServerFixtures))]
    public void Fixture_outcome_matches_the_production_codec(string id)
    {
        var fixture = Corpus["fixtures"]!.AsArray().Single(f => f!["id"]!.GetValue<string>() == id)!.AsObject();
        var input = fixture["category"]!.GetValue<string>() == "L"
            ? fixture["raw"]!.GetValue<string>()
            : fixture["fields"]!.ToJsonString();
        var outcome = Codec.ParseList(Encoding.UTF8.GetBytes(input), "fields", 10);
        var expect = fixture["expect"]!.AsObject();

        if (expect["outcome"] is JsonValue v && v.TryGetValue<string>(out var s) && s == "valid")
        {
            Assert.True(outcome.Succeeded, string.Join("; ", outcome.Problems.Select(static p => $"{p.Path} {p.Code}")));
            var expected = expect["canonical"]!.AsArray();
            Assert.Equal(expected.Count, outcome.Fields.Length);
            for (var i = 0; i < expected.Count; i++)
            {
                var actual = JsonNode.Parse(outcome.Fields[i].CanonicalFieldJson)!;
                Assert.True(JsonNode.DeepEquals(expected[i], actual), $"canonical {i}: {actual.ToJsonString()}");
                Assert.Equal(MemberOrder(expected[i]!), MemberOrder(actual));
            }

            return;
        }

        var status = expect["outcome"]!.GetValue<int>();
        Assert.False(outcome.Succeeded);
        var expectedClass = status == 400 ? RequirementFieldProblemClass.InvalidRequest : RequirementFieldProblemClass.RuleViolation;
        Assert.All(outcome.Problems, p => Assert.Equal(expectedClass, p.Class));
        Assert.Equal(
            expect["errors"]!.AsArray().Select(static e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())),
            outcome.Problems.Select(static p => (p.Path, p.Code)));
        Assert.Equal(expect["truncated"]?.GetValue<bool>() ?? false, outcome.Truncated);
    }

    private static string MemberOrder(JsonNode node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.Select(static kv => kv.Key + ":" + MemberOrder(kv.Value!))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(static n => MemberOrder(n!))) + "]",
        _ => "v",
    };

    private static JsonObject LoadCorpus()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        var path = Path.Combine(dir!.FullName, "tests", "contracts", "requirement-fields", "fixtures.json");
        return JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = true })!.AsObject();
    }
}
