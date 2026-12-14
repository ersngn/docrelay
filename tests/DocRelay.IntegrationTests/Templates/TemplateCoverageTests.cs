using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.Templates;
using DocRelay.Templates.Infrastructure.RequirementFields;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Templates.TemplateTestKit;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// Further T02 rows: PAR-1 (the shared T01 corpus through both field routes), PER-2 on every emitting route, IDM-5 (lost
/// acknowledgements), the read chain's metadata-slot 503 before 404 (PRE-1, §21.6), ADM-6 (unknown-length bodies against a
/// full budget) and FEAS-T at host start.
/// </summary>
public sealed class TemplateCoverageTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private TemplateTestKit kit = null!;

    // PAR-1 sends the whole corpus (73+ fixtures) through two routes: test-only route limits above the corpus size.
    public async ValueTask InitializeAsync() => kit = await TemplateTestKit.CreateAsync(fixture, nameof(TemplateCoverageTests), new Dictionary<string, string?>
    {
        ["Templates:RateLimits:CreateTemplate:PermitLimit"] = "1000",
        ["Templates:RateLimits:ReplaceTemplateFields:PermitLimit"] = "1000",
        ["Templates:RateLimits:GetTemplateDraft:PermitLimit"] = "1000",
    }, probe: true);

    public ValueTask DisposeAsync() => kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PAR_1_the_shared_corpus_classifies_identically_through_create_and_replace()
    {
        var codec = new RequirementFieldCodec();
        var corpus = JsonNode.Parse(File.ReadAllText(RequirementFieldProbeTests.CorpusPath()),
            documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = true })!;
        var (id, _) = await kit.TemplateAsync("Corpus");
        var count = 0;
        foreach (var f in corpus["fixtures"]!.AsArray())
        {
            var fixtureId = f!["id"]!.GetValue<string>();
            var list = f["category"]!.GetValue<string>() == "L" ? f["raw"]!.GetValue<string>() : f["fields"]!.ToJsonString();
            var direct = codec.ParseList(Encoding.UTF8.GetBytes(list), "fields", 10);
            var (_, draftTag, _) = await kit.DraftAsync(id);
            using var replaced = await kit.ReplaceAsync(kit.Owner.Browser, id, "{\"fields\":" + list + "}", draftTag);
            using var created = await kit.CreateAsync(kit.Owner.Browser, "{\"name\":\"C\",\"fields\":" + list + "}");
            foreach (var (route, response, success) in new[] { ("replace", replaced, HttpStatusCode.OK), ("create", created, HttpStatusCode.Created) })
            {
                if (!direct.Succeeded)
                {
                    var expected = direct.Problems.Any(static p => p.Class == RequirementFieldProblemClass.InvalidRequest) ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity;
                    Assert.True(expected == response.StatusCode, $"{fixtureId} {route}: {(int)response.StatusCode}");
                    Assert.Equal(direct.Problems.Select(static p => (p.Path, p.Code)), await ErrorsAsync(response));
                    continue;
                }

                var rules = TemplateFieldListRules.Check(direct.Fields.Select(static x => new FieldIdentity(x.Field.FieldKey, x.Field.Position)).ToList());
                if (rules.Count > 0)
                {
                    // Codec-valid but not a valid template list: the list rules' 422 (KEY-1), the codec's verdict unchanged.
                    Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{fixtureId} {route}: {(int)response.StatusCode}");
                    continue;
                }

                Assert.True(success == response.StatusCode, $"{fixtureId} {route}: {(int)response.StatusCode}");
            }

            if (direct.Succeeded && replaced.StatusCode == HttpStatusCode.OK)
            {
                var emitted = (await JsonAsync(replaced)).GetProperty("fields").EnumerateArray().Select(static x => x.GetRawText()).ToList();
                Assert.Equal(direct.Fields.OrderBy(static x => x.Field.Position).Select(static x => x.CanonicalFieldJson), emitted);
            }

            count++;
        }

        Assert.True(count >= 73);
    }

    [Fact]
    public async Task PER_2_a_stored_fault_is_a_500_without_content_on_every_emitting_route_and_no_draft_is_created()
    {
        var (id, _) = await kit.TemplateAsync("T", null, Field("secret_key", 0));
        var (draftId, _, _) = await kit.DraftAsync(id);
        await kit.PublishDraftAsync(id, draftId);
        await Admin.ExecAsync(kit.Db, "UPDATE templates.template_fields SET config = '{\"schemaVersion\":9}'::jsonb WHERE template_version_id = $1", draftId);
        using var view = await kit.GetAsync(kit.Owner.Browser, id);
        foreach (var (route, call) in new (string, Func<Task<HttpResponseMessage>>)[]
        {
            ("version", () => kit.GetVersionAsync(kit.Owner.Browser, id, draftId)),
            ("versions", () => kit.ListVersionsAsync(kit.Owner.Browser, id)),
            ("create draft", () => kit.CreateDraftAsync(kit.Owner.Browser, id, ETag(view))),
        })
        {
            using var response = await call();
            Assert.True(response.StatusCode == HttpStatusCode.InternalServerError, $"{route}: {(int)response.StatusCode}");
            Assert.DoesNotContain("secret_key", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(0, await Admin.ScalarAsync<long>(kit.Db, "SELECT count(*) FROM templates.template_versions WHERE template_id = $1 AND status = 'draft'", id));
    }

    [Fact]
    public async Task IDM_5_a_lost_acknowledgement_replays_creates_and_gives_412_to_If_Match_writes()
    {
        var (id, templateTag) = await kit.TemplateAsync("T", null, Field("a", 0));
        var (_, draftTag, _) = await kit.DraftAsync(id);
        using (var once = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), draftTag))
        using (var again = await kit.ReplaceAsync(kit.Owner.Browser, id, FieldsBody(Field("b", 0)), draftTag))
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.PreconditionFailed), (once.StatusCode, again.StatusCode));
        }

        using (var once = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"N"}""", templateTag))
        using (var again = await kit.PatchAsync(kit.Owner.Browser, id, """{"name":"N"}""", templateTag))
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.PreconditionFailed), (once.StatusCode, again.StatusCode));
        }
    }

    [Fact]
    public async Task PRE_1_a_read_whose_metadata_slot_times_out_is_503_before_its_404()
    {
        var workspace = AccountingKey.Workspace(kit.WorkspaceId);
        var gate = kit.Host.Services.GetRequiredService<IResourceAdmission>();
        var held = new List<IDisposable>();
        foreach (var principal in new[] { "member-a", "member-b" }) // the workspace's metadata share (2)
        {
            var (outcome, slot) = await gate.AcquireTransactionSlotAsync("templates", principal, workspace, SlotKind.Metadata, Ct);
            Assert.Equal(AdmissionOutcome.Granted, outcome);
            held.Add(slot!);
        }

        using (var response = await kit.GetDraftAsync(kit.Owner.Browser, Guid.NewGuid()))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode); // the slot wait expired before the 404 could be known
            Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
        }

        held.ForEach(static s => s.Dispose());
        using var after = await kit.GetDraftAsync(kit.Owner.Browser, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
    }

    [Fact]
    public async Task ADM_6_an_unknown_length_body_against_a_full_budget_is_a_bounded_503_holding_nothing()
    {
        var holders = new List<IAdmissionReservation>();
        while (600 * MiB - kit.Gate.Snapshot("templates").Bytes - 100 * MiB is var free && free > 0)
        {
            holders.Add(await kit.HoldAsync(Math.Min(free, 100 * MiB)));
        }

        // 100 MiB free; an unknown-length body reserves R_max (112 MiB) up front, never step-wise top-ups.
        var content = new StreamContentWithoutLength(Encoding.UTF8.GetBytes(CreateBody("T", null, Field("a", 0))));
        using (var response = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(), new RawContent(content),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
        }

        var s = kit.Gate.Snapshot("templates");
        Assert.Equal((0, 0, 0), (s.ByteWaiters, s.Slots, s.SlotWaiters)); // the waiter was removed; it held nothing
        holders.ForEach(static h => h.Dispose());
        using var admitted = await kit.Owner.Browser.SendAsync(HttpMethod.Post, kit.Path(),
            new RawContent(new StreamContentWithoutLength(Encoding.UTF8.GetBytes(CreateBody("T", null, Field("a", 0))))),
            headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() });
        Assert.Equal(HttpStatusCode.Created, admitted.StatusCode);
    }

    [Theory]
    [InlineData("Admission:Pools:templates:WorkspaceBytes", "100000000", "FEAS-1")]
    [InlineData("Admission:Pools:templates:LargestReservationBytes", "67108864", "FEAS-1 R_top >= the largest reservation of Templates")] // R_max 112 MiB > 64 MiB (code review M-1)
    [InlineData("Admission:Pools:templates:UnattributedBytes", "200000000", "FEAS-8")]
    [InlineData("Admission:Pools:templates:WorkspaceSlots", "6", "FEAS-C1")]
    [InlineData("Admission:Lookup:MaxJoiners", "100", "FEAS-C4")]
    [InlineData("Templates:Admission:ResponseDeadlineMax", "00:04:00", "FEAS-6")] // 240 s < 30 s + 16 MiB / 64 KiB/s
    [InlineData("Templates:Admission:ResponseDeadlineMax", "00:04:00", "OD-T02-20", "Templates:Admission:MaxVersionBytes", "229376")] // FEAS-6 met
    public async Task FEAS_T_the_host_refuses_to_start_naming_the_violated_condition(string key, string value, string condition, string? key2 = null, string? value2 = null)
    {
        var settings = AdmissionSettings();
        settings[key] = value;
        if (key2 is not null)
        {
            settings[key2] = value2;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => TestApiHost.StartAsync(settings: settings));
        Assert.Contains(condition, error.ToString(), StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<(string, string)>> ErrorsAsync(HttpResponseMessage response)
    {
        var body = await JsonAsync(response);
        return body.TryGetProperty("errors", out var errors)
            ? [.. errors.EnumerateArray().Select(static e => (e.GetProperty("field").GetString()!, e.GetProperty("code").GetString()!))]
            : [];
    }

    private sealed class StreamContentWithoutLength : HttpContent
    {
        private readonly byte[] _body;

        public StreamContentWithoutLength(byte[] body)
        {
            _body = body;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(_body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
