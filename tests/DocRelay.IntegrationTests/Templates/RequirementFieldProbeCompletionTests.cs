using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Templates.Infrastructure.RequirementFields;
using DocRelay.Tests.RequirementConsumer.Application;
using static DocRelay.IntegrationTests.Templates.RequirementProbeKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03 matrix reconciliation (§7): the probe rows whose existing tests covered only part of the scenario. TM-29
/// every problem class in TR and EN with localized titles; TM-37 the probe command's <c>ToString</c>; TM-39 the problem
/// cap and TM-68 the path limit through the probe; TM-59 a seeded generated and adversarial corpus through the codec
/// and the probe. Synthetic data only.
/// </summary>
public sealed class RequirementFieldProbeCompletionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly RequirementFieldCodec Codec = new();
    private RequirementProbeKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await RequirementProbeKit.CreateAsync(fixture, nameof(RequirementFieldProbeCompletionTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private Task<HttpResponseMessage> Send(byte[] body, string? language = null) =>
        _kit.Owner.Browser.SendAsync(HttpMethod.Post, RequirementProbeKit.Path(_kit.WorkspaceId), new RawBytes(body, "application/json"),
            headers: language is null ? null : new Dictionary<string, string> { ["Accept-Language"] = language });

    public static TheoryData<string, byte[], HttpStatusCode, string, string, string> Tm29Cases()
    {
        var data = new TheoryData<string, byte[], HttpStatusCode, string, string, string>();
        foreach (var language in new[] { "tr", "en" })
        {
            data.Add($"malformed {language}", Encoding.UTF8.GetBytes("{\"fields\":["), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "body:INVALID_FORMAT", language);
            data.Add($"non-UTF-8 {language}", [.. "{\"fields\":[\""u8, 0xC3, 0x28, .. "\"]}"u8], HttpStatusCode.BadRequest, "VALIDATION_FAILED", "body:INVALID_FORMAT", language);
            data.Add($"non-object {language}", Encoding.UTF8.GetBytes("[]"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "body:INVALID_FORMAT", language);
            data.Add($"400 field {language}", Encoding.UTF8.GetBytes("""{"fields":[{"fieldKey":"ad","label":"","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}"""),
                HttpStatusCode.BadRequest, "VALIDATION_FAILED", "fields[0].label:REQUIRED", language);
            data.Add($"422 rule {language}", Encoding.UTF8.GetBytes("""{"fields":[{"fieldKey":"n","label":"N","isRequired":true,"position":0,"type":"number","config":{"schemaVersion":1,"min":5,"max":1,"scale":0}}]}"""),
                HttpStatusCode.UnprocessableEntity, "DOMAIN_VALIDATION_FAILED", "fields[0].config.max:OUT_OF_RANGE", language);
        }

        return data;
    }

    [Theory] // TM-29: every class in TR and EN; Problems with errors[], localized, never 500
    [MemberData(nameof(Tm29Cases))]
    public async Task TM_29_every_problem_class_is_localized_in_TR_and_EN(string name, byte[] body, HttpStatusCode status, string code, string error, string language)
    {
        using var response = await Send(body, language);
        var problem = await ProblemAsync(response);
        Assert.True(problem.Status == status, name);
        Assert.Equal(code, problem.Code);
        Assert.Equal([(error.Split(':')[0], error.Split(':')[1])], problem.Errors);
        Assert.Equal(language, response.Content.Headers.ContentLanguage.Single());
        var title = (await JsonAsync(response)).GetProperty("title").GetString();
        Assert.Equal(ProblemTexts.Title(code, CultureInfo.GetCultureInfo(language)), title);
        Assert.NotEqual(ProblemTexts.Title(code, CultureInfo.GetCultureInfo(language == "tr" ? "en" : "tr")), title);
    }

    [Fact] // TM-37 (consumer command): ToString carries no field text and no bytes
    public void TM_37_the_probe_command_ToString_carries_no_text_or_bytes()
    {
        var json = Encoding.UTF8.GetBytes("""[{"fieldKey":"gizli","label":"Gizli etiket \u015f","isRequired":true}]""");
        var text = new ProbeFieldsCommand(Guid.Parse("11111111-2222-3333-4444-555555555555"), json).ToString();
        Assert.DoesNotContain("gizli", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("etiket", text, StringComparison.Ordinal);
        Assert.DoesNotContain("123", text, StringComparison.Ordinal); // no byte values
        Assert.Contains($"{json.Length} bytes", text, StringComparison.Ordinal);
    }

    [Theory] // TM-39 (cap) and TM-68 (paths unchanged, at most 200 characters) through the probe
    [InlineData("""{"fieldKey":"k{0}","label":"","isRequired":true,"position":{0},"type":"date","config":{"schemaVersion":1}}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"fieldKey":"k{0}","label":"L","isRequired":true,"position":{0},"type":"number","config":{"schemaVersion":1,"min":5,"max":1,"scale":0}}""", HttpStatusCode.UnprocessableEntity)]
    public async Task TM_39_TM_68_the_problem_cap_and_every_path_match_the_port(string template, HttpStatusCode status)
    {
        var list = "[" + string.Join(",", Enumerable.Range(0, 12).Select(i => template.Replace("{0}", i.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))) + "]";
        var direct = Codec.ParseList(Encoding.UTF8.GetBytes(list), "fields", 10);
        Assert.Equal(10, direct.Problems.Length);
        Assert.True(direct.Truncated);
        using var response = await Send(Encoding.UTF8.GetBytes("{\"fields\":" + list + "}"));
        var problem = await ProblemAsync(response);
        Assert.Equal(status, problem.Status);
        Assert.Equal(direct.Problems.Select(static p => (p.Path, p.Code)), problem.Errors);
        Assert.All(problem.Errors, static e => Assert.True(e.Field.Length <= 200, e.Field));
    }

    [Fact] // TM-59: seeded generated and adversarial inputs through ParseList and the probe: never throw, never 500, bounded time
    public async Task TM_59_generated_and_adversarial_inputs_never_throw_or_answer_500()
    {
        var inputs = new List<(string Name, byte[] List)>();
        var corpus = JsonNode.Parse(File.ReadAllText(RequirementFieldProbeTests.CorpusPath()), documentOptions: new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties = true })!;
        var lists = corpus["fixtures"]!.AsArray().Select(static f => f!["category"]!.GetValue<string>() == "L" ? f["raw"]!.GetValue<string>() : f["fields"]!.ToJsonString()).ToArray();
        string[] tokens = ["\\u0000", "\\ud800", "\\udc00", "\\uD83D\\uDE00", "\"", "{", "}", "[", "]", ",", ":", "1e400", "-0", "null", "\\", "\\u2028", "\\u00ff"];
        var random = new Random(20261212);
        for (var i = 0; i < 300; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(lists[random.Next(lists.Length)]).ToList();
            switch (random.Next(4))
            {
                case 0: // truncate
                    bytes = bytes.Take(random.Next(1, Math.Max(2, bytes.Count))).ToList();
                    break;
                case 1: // replace a byte with any byte value (invalid UTF-8 included)
                    bytes[random.Next(bytes.Count)] = (byte)random.Next(256);
                    break;
                case 2: // insert a token
                    bytes.InsertRange(random.Next(bytes.Count), Encoding.UTF8.GetBytes(tokens[random.Next(tokens.Length)]));
                    break;
                default: // insert an invalid UTF-8 sequence
                    bytes.InsertRange(random.Next(bytes.Count), new byte[][] { [0xC3, 0x28], [0xFF], [0xED, 0xA0, 0x80], [0xF4, 0x90, 0x80, 0x80] }[random.Next(4)]);
                    break;
            }

            inputs.Add(($"generated {i}", [.. bytes]));
        }

        const string Head = "[{\"fieldKey\":\"k\",\"label\":\"L\",\"isRequired\":true,\"position\":0,\"type\":\"short_text\",\"config\":{\"schemaVersion\":1,\"minLength\":0,\"maxLength\":200";
        inputs.Add(("depth 10000", Encoding.UTF8.GetBytes(Head + ",\"x\":" + new string('[', 10_000) + new string(']', 10_000) + "}}]")));
        inputs.Add(("1 MB member name", Encoding.UTF8.GetBytes(Head + ",\"" + new string('n', 1 << 20) + "\":1}}]")));
        inputs.Add(("every escape", Encoding.UTF8.GetBytes("[{\"fieldKey\":\"k\",\"label\":\"\\b\\f\\n\\r\\t\\/\\\\\\\"" + string.Concat(Enumerable.Range(0, 0x20).Select(static c => $"\\u{c:x4}")) + "\",\"isRequired\":true,\"position\":0,\"type\":\"date\",\"config\":{\"schemaVersion\":1}}]")));

        foreach (var (name, list) in inputs)
        {
            var clock = Stopwatch.StartNew();
            var outcome = Codec.ParseList(list, "fields", 10); // never throws
            Assert.True(outcome.Succeeded || outcome.Problems.Length > 0, name);
            using var response = await Send([.. "{\"fields\":"u8, .. list, .. "}"u8]);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity, $"{name}: {(int)response.StatusCode}");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"{name}: {clock.Elapsed}");
        }

        Assert.Equal(303, inputs.Count);
    }
}
