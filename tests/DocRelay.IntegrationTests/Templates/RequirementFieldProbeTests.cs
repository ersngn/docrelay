using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DocRelay.IntegrationTests.Database;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using DocRelay.Tests.RequirementConsumer.Application;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DocRelay.IntegrationTests.Templates.RequirementProbeKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03: the test-only representative consumer probe (T01 design §5.3–§5.4) on the real pipeline: session, CSRF,
/// authorization, validation (400), tenant transaction, handler (422) and the F03 ProblemDetails mapping. It persists
/// nothing. Rows: TM-29, TM-30, TM-39, TM-41, TM-42, TM-53 (host), TM-60, TM-68, TM-69, TM-79, TM-80, TM-82.
/// </summary>
public sealed class RequirementFieldProbeTests(PostgresFixture fixture) : IAsyncLifetime
{
    private RequirementProbeKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await RequirementProbeKit.CreateAsync(fixture, nameof(RequirementFieldProbeTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private const string Valid = """{"fieldKey":"ad","label":"Ad","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}""";

    private Task<HttpResponseMessage> Post(string body, string contentType = "application/json", string? language = null) =>
        PostAsync(_kit.Owner.Browser, _kit.WorkspaceId, body, contentType, language);

    [Fact]
    public async Task TM_29_a_valid_list_answers_200_with_the_canonical_fields_and_persists_nothing()
    {
        var before = await RowsAsync();
        using var response = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\" A\\u0064 \"", StringComparison.Ordinal) + "]}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var fields = (await JsonAsync(response)).GetProperty("fields");
        Assert.Equal(Valid, fields[0].GetRawText());
        Assert.Equal(before, await RowsAsync());
    }

    [Fact]
    public async Task TM_29_TM_30_value_problems_are_400_and_relation_problems_422_in_TR_and_EN()
    {
        foreach (var language in new[] { "tr", "en" })
        {
            using var bad = await Post("""{"fields":[{"fieldKey":"ad","label":"","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}""", language: language);
            var problem = await ProblemAsync(bad);
            Assert.Equal((HttpStatusCode.BadRequest, "VALIDATION_FAILED"), (problem.Status, problem.Code));
            Assert.Equal([("fields[0].label", "REQUIRED")], problem.Errors);
            Assert.Equal(language, bad.Content.Headers.ContentLanguage.Single());

            using var relation = await Post("""{"fields":[{"fieldKey":"n","label":"N","isRequired":true,"position":0,"type":"number","config":{"schemaVersion":1,"min":5,"max":1,"scale":0}}]}""", language: language);
            var rule = await ProblemAsync(relation);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "DOMAIN_VALIDATION_FAILED"), (rule.Status, rule.Code));
            Assert.Equal([("fields[0].config.max", "OUT_OF_RANGE")], rule.Errors);
        }
    }

    [Fact]
    public async Task TM_41_mis_cased_type_and_unknown_config_member_are_400_on_the_documented_paths()
    {
        using var type = await Post("{\"fields\":[" + Valid.Replace("\"date\"", "\"File\"", StringComparison.Ordinal) + "]}");
        Assert.Equal([("fields[0].type", "INVALID")], (await ProblemAsync(type)).Errors);
        using var member = await Post("{\"fields\":[" + Valid.Replace("{\"schemaVersion\":1}", "{\"schemaVersion\":1,\"x\":1}", StringComparison.Ordinal) + "]}");
        Assert.Equal([("fields[0].config", "INVALID")], (await ProblemAsync(member)).Errors);
    }

    public static TheoryData<string, string> EnvelopeDefects() => new()
    {
        { "malformed", "{\"fields\":[" },
        { "not an object", "[]" },
        { "unknown envelope member", "{\"fields\":[],\"x\":1}" },
        { "duplicate envelope member", "{\"fields\":[],\"fields\":[]}" },
        { "depth 7", "{\"fields\":[{\"config\":{\"options\":[{\"value\":[[1]]}]}}]}" },
        { "empty body", "" },
        { "missing fields", "{}" },
        { "fields null", "{\"fields\":null}" },
        { "fields not an array", "{\"fields\":{}}" },
        { "trailing content", "{\"fields\":[]} {}" },
    };

    [Theory] // TM-42
    [MemberData(nameof(EnvelopeDefects))]
    public async Task TM_42_an_unreadable_envelope_is_one_400_error_at_body(string name, string body)
    {
        using var response = await Post(body);
        var problem = await ProblemAsync(response);
        Assert.True(problem.Status == HttpStatusCode.BadRequest, name);
        Assert.Equal([("body", "INVALID_FORMAT")], problem.Errors);
    }

    [Fact] // TM-42
    public async Task TM_42_a_non_json_content_type_and_invalid_utf8_are_one_400_error_at_body()
    {
        using var text = await Post("{\"fields\":[]}", "text/plain");
        Assert.Equal([("body", "INVALID_FORMAT")], (await ProblemAsync(text)).Errors);
        using var bytes = await PostBytesAsync(_kit.Owner.Browser, _kit.WorkspaceId, [.. "{\"fields\":[\""u8, 0xC3, 0x28, .. "\"]}"u8]);
        Assert.Equal([("body", "INVALID_FORMAT")], (await ProblemAsync(bytes)).Errors);
    }

    [Fact] // TM-79, TM-80 through HTTP
    public async Task TM_79_TM_80_field_count_supplementary_characters_escapes_nul_and_surrogates()
    {
        var hundredOne = "{\"fields\":[" + string.Join(',', Enumerable.Range(0, 101).Select(static _ => Valid)) + "]}";
        using var many = await Post(hundredOne);
        Assert.Equal([("fields", "OUT_OF_RANGE")], (await ProblemAsync(many)).Errors);

        var e = "\\ud83d\\ude00";
        using var ok = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\"" + string.Concat(Enumerable.Repeat(e, 160)) + "\"", StringComparison.Ordinal) + "]}");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var tooLong = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\"" + string.Concat(Enumerable.Repeat(e, 161)) + "\"", StringComparison.Ordinal) + "]}");
        Assert.Equal([("fields[0].label", "TOO_LONG")], (await ProblemAsync(tooLong)).Errors);

        using var escaped = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\"\\u015eirket\"", StringComparison.Ordinal) + "]}");
        using var raw = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\"\u015eirket\"", StringComparison.Ordinal) + "]}");
        Assert.Equal((await JsonAsync(escaped)).GetRawText(), (await JsonAsync(raw)).GetRawText());

        using var nul = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\"a\\u0000\"", StringComparison.Ordinal) + "]}");
        Assert.Equal([("fields[0].label", "INVALID")], (await ProblemAsync(nul)).Errors);
        using var surrogate = await Post("{\"fields\":[" + Valid.Replace("\"Ad\"", "\"a\\ud800\"", StringComparison.Ordinal) + "]}");
        Assert.Equal([("fields[0].label", "INVALID_FORMAT")], (await ProblemAsync(surrogate)).Errors);
    }

    [Fact] // C-5 through HTTP: cap, truncation at a field boundary, 400 before 422
    public async Task Problems_are_capped_at_10_and_400_hides_422_across_the_list()
    {
        var options = string.Join(',', Enumerable.Range(0, 100).Select(static i => $"{{\"value\":\"\",\"label\":\"L{i}\"}}"));
        using var capped = await Post("{\"fields\":[{\"fieldKey\":\"c\",\"label\":\"C\",\"isRequired\":true,\"position\":0,\"type\":\"single_choice\",\"config\":{\"schemaVersion\":1,\"options\":[" + options + "]}}]}");
        var problem = await ProblemAsync(capped);
        Assert.Equal(10, problem.Errors.Length);
        Assert.Equal("fields[0].config.options[9].value", problem.Errors[9].Field);

        using var mixed = await Post("""{"fields":[{"fieldKey":"n","label":"N","isRequired":true,"position":0,"type":"number","config":{"schemaVersion":1,"min":5,"max":1,"scale":0}},{"fieldKey":"d","label":"","isRequired":true,"position":1,"type":"date","config":{"schemaVersion":1}}]}""");
        Assert.Equal((HttpStatusCode.BadRequest, (string?)"VALIDATION_FAILED"), ((await ProblemAsync(mixed)).Status, (await ProblemAsync(mixed)).Code));
    }

    [Fact] // TM-39, TM-68: the probe classifies the whole fixture corpus exactly like the port called directly
    public async Task TM_39_the_probe_matches_the_port_on_the_shared_corpus()
    {
        var codec = new RequirementFieldCodec();
        var corpus = JsonNode.Parse(File.ReadAllText(CorpusPath()), documentOptions: new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties = true })!;
        var count = 0;
        foreach (var f in corpus["fixtures"]!.AsArray())
        {
            var list = f!["category"]!.GetValue<string>() == "L" ? f["raw"]!.GetValue<string>() : f["fields"]!.ToJsonString();
            var direct = codec.ParseList(Encoding.UTF8.GetBytes(list), "fields", 10);
            using var response = await Post("{\"fields\":" + list + "}");
            var id = f["id"]!.GetValue<string>();
            if (direct.Succeeded)
            {
                Assert.True(response.StatusCode == HttpStatusCode.OK, id);
                var fields = (await JsonAsync(response)).GetProperty("fields").EnumerateArray().Select(static x => x.GetRawText());
                Assert.Equal(direct.Fields.Select(static x => x.CanonicalFieldJson), fields);
            }
            else
            {
                var expectedStatus = direct.Problems.Any(static p => p.Class == RequirementFieldProblemClass.InvalidRequest) ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity;
                var problem = await ProblemAsync(response);
                Assert.True(problem.Status == expectedStatus, id);
                Assert.Equal(direct.Problems.Select(static p => (p.Path, p.Code)), problem.Errors);
            }

            count++;
        }

        Assert.True(count >= 73);
    }

    [Fact] // TM-69
    public async Task TM_69_the_validator_and_the_handler_parse_the_same_request_owned_memory()
    {
        var observations = _kit.Default.Services.GetRequiredService<ProbeObservations>();
        observations.Clear();
        using var response = await Post("{\"fields\":[" + Valid + "]}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seen = observations.Snapshot();
        Assert.Equal(2, seen.Count);
        Assert.Equal(["validator", "handler"], seen.Select(static s => s.Stage));
        Assert.Same(seen[0].Array, seen[1].Array);
        Assert.Equal((seen[0].Offset, seen[0].Length), (seen[1].Offset, seen[1].Length));
        Assert.Equal(("{\"fields\":[" + Valid + "]}").Length, seen[0].Array.Length);
        Assert.Equal(10, seen[0].Offset);
    }

    [Fact] // TM-53 (host): the composed host resolves the one production codec as a singleton
    public void TM_53_the_composed_host_resolves_the_production_codec_singleton()
    {
        var services = _kit.Default.Services;
        Assert.IsType<RequirementFieldCodec>(services.GetRequiredService<IRequirementFieldCodec>());
        using var a = services.CreateScope();
        using var b = services.CreateScope();
        Assert.Same(a.ServiceProvider.GetRequiredService<IRequirementFieldCodec>(), b.ServiceProvider.GetRequiredService<IRequirementFieldCodec>());
        Assert.Same(services.GetRequiredService<IRequirementFieldCodec>(), services.GetRequiredService<ProbeCodecWitness>().Codec);
    }

    [Fact] // TM-82
    public async Task TM_82_a_non_member_gets_404_and_a_viewer_403_before_any_codec_call()
    {
        var (host, counter, owner, workspace) = await _kit.CountingAsync();
        var outsider = await _kit.Workspaces.SignedInUserAsync(host);
        var viewer = await _kit.MemberAsync(host, workspace, "viewer");
        var body = "{\"fields\":[" + Valid + "]}";

        using (var notFound = await PostAsync(outsider.Browser, workspace, body))
        {
            Assert.Equal((HttpStatusCode.NotFound, (string?)"NOT_FOUND"), ((await ProblemAsync(notFound)).Status, (await ProblemAsync(notFound)).Code));
        }

        using (var forbidden = await PostAsync(viewer.Browser, workspace, body))
        {
            Assert.Equal((HttpStatusCode.Forbidden, (string?)"FORBIDDEN"), ((await ProblemAsync(forbidden)).Status, (await ProblemAsync(forbidden)).Code));
        }

        Assert.Equal(0, counter.ParseLists);
        using var allowed = await PostAsync(owner.Browser, workspace, body);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(2, counter.ParseLists); // validator + handler: every ParseList call is counted (C-9 memory)
    }

    [Fact] // TM-60
    public async Task TM_60_without_the_validator_the_handler_still_answers_400_for_value_problems()
    {
        var (host, _, owner, workspace) = await _kit.CountingAsync(static services =>
            services.RemoveAll<DocRelay.BuildingBlocks.Application.Validation.IRequestValidator<ProbeFieldsCommand>>());
        using var response = await PostAsync(owner.Browser, workspace, """{"fields":[{"fieldKey":"ad","label":"","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}""");
        var problem = await ProblemAsync(response);
        Assert.Equal((HttpStatusCode.BadRequest, (string?)"VALIDATION_FAILED"), (problem.Status, problem.Code));
        Assert.Equal([("fields[0].label", "REQUIRED")], problem.Errors);
    }

    [Fact] // CSRF is enforced on the probe like on every state-changing route
    public async Task The_probe_requires_csrf()
    {
        using var response = await _kit.Owner.Browser.SendAsync(HttpMethod.Post, Path(_kit.WorkspaceId), new Identity.RawJson("{\"fields\":[]}"), withCsrf: false);
        Assert.Equal("CSRF_INVALID", (await ProblemAsync(response)).Code);
    }

    private Task<(long Outbox, long Idempotency)> RowsAsync() => RowsAsync(_kit.Db, _kit.WorkspaceId);

    internal static async Task<(long Outbox, long Idempotency)> RowsAsync(IsolatedDatabase db, Guid workspaceId) =>
        (await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1", workspaceId),
            await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1", workspaceId));

    internal static string CorpusPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(System.IO.Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return System.IO.Path.Combine(dir!.FullName, "tests", "contracts", "requirement-fields", "fixtures.json");
    }
}

/// <summary>
/// T01-T03 TM-81R (architect review MAJOR-4): the validator's ParseList outcome must be unreachable by the time the
/// handler parses again (C-9 memory model: "the validator's outcome is unreachable before the handler's call").
/// Cumulative allocation counts cannot detect retention, so this is a lifetime assertion through a weak reference.
/// </summary>
public sealed class RequirementFieldRetentionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private RequirementProbeKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await RequirementProbeKit.CreateAsync(fixture, nameof(RequirementFieldRetentionTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [Fact]
    public async Task TM_81R_the_validator_outcome_is_collectable_before_the_handler_parses()
    {
        var observations = _kit.Default.Services.GetRequiredService<ProbeObservations>();
        observations.Clear();
        observations.CheckRetention = true;
        try
        {
            using var response = await PostAsync(_kit.Owner.Browser, _kit.WorkspaceId,
                """{"fields":[{"fieldKey":"a","label":"A","isRequired":true,"position":0,"type":"date","config":{"schemaVersion":1}}]}""");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(observations.ValidatorOutcomeAliveAtHandler ?? true, "the validator's outcome is still reachable at the handler");
        }
        finally
        {
            observations.CheckRetention = false;
        }
    }
}
