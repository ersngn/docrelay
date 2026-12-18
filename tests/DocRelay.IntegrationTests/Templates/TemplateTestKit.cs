using System.Net;
using System.Text;
using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T02 API kit: real business sessions, real control-plane and tenant persistence on PostgreSQL 17.8 (the W01/C01 kit), the
/// durable idempotency store, and <b>test-only</b> admission settings (never production values: every number is provisional
/// until the T02-T01 calibration gate). All data is synthetic.
/// </summary>
internal sealed class TemplateTestKit : IAsyncDisposable
{
    private TemplateTestKit(WorkspaceTestKit workspaces, TestApiHost host, SignedInUser owner, Guid workspaceId)
    {
        Workspaces = workspaces;
        Host = host;
        Owner = owner;
        WorkspaceId = workspaceId;
    }

    public WorkspaceTestKit Workspaces { get; }

    public TestApiHost Host { get; }

    public SignedInUser Owner { get; }

    public Guid WorkspaceId { get; }

    public IsolatedDatabase Db => Workspaces.Db;

    /// <summary>The test probe (only when created with <c>probe: true</c>).</summary>
    public TemplateProbe Probe => Host.Services.GetRequiredService<TemplateProbe>();

    public DocRelay.BuildingBlocks.Infrastructure.Admission.ResourceAdmissionGate Gate =>
        Host.Services.GetRequiredService<DocRelay.BuildingBlocks.Infrastructure.Admission.ResourceAdmissionGate>();

    /// <summary>
    /// Test-scaled VBM settings (never production values): R(S) = 500 × S with no constant, S_max = 224 KiB, so valid bodies of
    /// about 200 KB need reservations near R_max (112 MiB) and R(S_max) ≤ R_max holds (startup feasibility).
    /// </summary>
    public static Dictionary<string, string?> ScaledReads() => new()
    {
        ["Templates:Admission:ReadK"] = "500",
        ["Templates:Admission:ReadC"] = "0",
        ["Templates:Admission:MaxVersionBytes"] = "229376",
    };

    /// <summary><paramref name="count"/> valid date fields with a label of 160 and a help text of <paramref name="help"/> code points of <paramref name="unit"/>.</summary>
    public static string[] Large(int count, int help = 2000, string unit = "a", string prefix = "f") =>
        Enumerable.Range(0, count).Select(i => "{\"fieldKey\":\"" + prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "\",\"label\":\"" + new string('L', 160) + "\",\"helpText\":\"" + string.Concat(Enumerable.Repeat(unit, help))
            + "\",\"isRequired\":false,\"position\":" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"type\":\"date\",\"config\":{\"schemaVersion\":1}}").ToArray();

    /// <summary>A reservation held by the test itself for a synthetic principal and workspace (a parked holder).</summary>
    public async Task<IAdmissionReservation> HoldAsync(long bytes, string? principal = null, AccountingKey? key = null)
    {
        var (outcome, reservation) = await Host.Services.GetRequiredService<IResourceAdmission>().AcquireAsync(
            new AdmissionRequest("templates", principal ?? $"holder-{Guid.NewGuid():N}", key ?? AccountingKey.Workspace(Guid.NewGuid()), bytes),
            TestContext.Current.CancellationToken);
        Assert.Equal(AdmissionOutcome.Granted, outcome);
        return reservation!;
    }

    /// <summary>Test-only admission values (FEAS-1 to FEAS-8 hold: R_top 112 MiB ≤ P_u = P_cap 120 MiB; W 240, U 240, M 600 MiB).</summary>
    public static Dictionary<string, string?> AdmissionSettings(long budget = 600L << 20) => new()
    {
        ["Admission:Pools:templates:BudgetBytes"] = budget.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:LargestReservationBytes"] = (112L << 20).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:PrincipalBytes"] = (120L << 20).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:PrincipalUnattributedBytes"] = (120L << 20).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:WorkspaceBytes"] = (240L << 20).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Admission:Pools:templates:UnattributedBytes"] = (240L << 20).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public static async Task<TemplateTestKit> CreateAsync(
        PostgresFixture fixture, string owner, IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null,
        bool probe = false)
    {
        if (probe)
        {
            var then = afterComposition;
            afterComposition = services =>
            {
                TemplateProbe.Install(services);
                then?.Invoke(services);
            };
        }

        var settings = AdmissionSettings();
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var workspaces = await WorkspaceTestKit.CreateAsync(fixture, owner);
        var host = await workspaces.StartAsync(settings, afterComposition, durableIdempotency: true);
        var signedIn = await workspaces.SignedInUserAsync(host);
        using var created = await WorkspaceTestKit.CreateAsync(signedIn.Browser, WorkspaceTestKit.NewKey());
        var workspaceId = await WorkspaceTestKit.CreatedIdAsync(created);
        return new TemplateTestKit(workspaces, host, signedIn, workspaceId);
    }

    public async Task<SignedInUser> MemberAsync(string role, string status = "active", Guid? workspaceId = null)
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        await WorkspaceFixtures.AddMemberAsync(Db, workspaceId ?? WorkspaceId, user.UserId, role, status);
        return user;
    }

    public async Task<(SignedInUser Owner, Guid WorkspaceId)> OtherWorkspaceAsync()
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        using var created = await WorkspaceTestKit.CreateAsync(user.Browser, WorkspaceTestKit.NewKey());
        return (user, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    public static string NewKey() => $"t02-{Guid.NewGuid():N}";

    /// <summary>A valid <c>FieldInput</c> (a date field: no config members beyond the schema version).</summary>
    public static string Field(string key, int position, string label = "Synthetic") =>
        "{\"fieldKey\":" + JsonSerializer.Serialize(key) + ",\"label\":" + JsonSerializer.Serialize(label) + ",\"isRequired\":true,\"position\":"
        + position.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"type\":\"date\",\"config\":{\"schemaVersion\":1}}";

    public static string CreateBody(string name = "Onboarding", string? description = null, params string[] fields)
    {
        var builder = new StringBuilder("{\"name\":").Append(JsonSerializer.Serialize(name));
        if (description is not null)
        {
            builder.Append(",\"description\":").Append(JsonSerializer.Serialize(description));
        }

        return builder.Append(",\"fields\":[").Append(string.Join(',', fields)).Append("]}").ToString();
    }

    public static string FieldsBody(params string[] fields) => "{\"fields\":[" + string.Join(',', fields) + "]}";

    public string Path(Guid? workspaceId = null) => $"/workspaces/{workspaceId ?? WorkspaceId:D}/templates";

    public Task<HttpResponseMessage> CreateAsync(SessionBrowser browser, string json, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, Path(workspaceId), new RawJson(json), headers: Headers(null, key ?? NewKey()));

    public Task<HttpResponseMessage> GetAsync(SessionBrowser browser, Guid templateId, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, $"{Path(workspaceId)}/{templateId:D}", null);

    public Task<HttpResponseMessage> ListAsync(SessionBrowser browser, string query = "", Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, Path(workspaceId) + query, null);

    public Task<HttpResponseMessage> PatchAsync(SessionBrowser browser, Guid templateId, string json, string? ifMatch, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Patch, $"{Path(workspaceId)}/{templateId:D}", new RawJson(json), headers: Headers(ifMatch, null));

    public Task<HttpResponseMessage> CreateDraftAsync(SessionBrowser browser, Guid templateId, string? ifMatch, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, $"{Path(workspaceId)}/{templateId:D}/draft", null, headers: Headers(ifMatch, key ?? NewKey()));

    public Task<HttpResponseMessage> GetDraftAsync(SessionBrowser browser, Guid templateId, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, $"{Path(workspaceId)}/{templateId:D}/draft", null);

    public Task<HttpResponseMessage> ReplaceAsync(SessionBrowser browser, Guid templateId, string json, string? ifMatch, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Put, $"{Path(workspaceId)}/{templateId:D}/draft", new RawJson(json), headers: Headers(ifMatch, null));

    public Task<HttpResponseMessage> GetVersionAsync(SessionBrowser browser, Guid templateId, Guid versionId, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, $"{Path(workspaceId)}/{templateId:D}/versions/{versionId:D}", null);

    public Task<HttpResponseMessage> ListVersionsAsync(SessionBrowser browser, Guid templateId, string query = "", Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, $"{Path(workspaceId)}/{templateId:D}/versions{query}", null);

    /// <summary>T03 publishTemplate: <c>If-Match</c> (draft tag) and <c>X-Template-If-Match</c> (template tag); null omits a header.</summary>
    public Task<HttpResponseMessage> PublishAsync(SessionBrowser browser, Guid templateId, string? draftTag, string? templateTag, string? key = null, Guid? workspaceId = null)
    {
        var headers = Headers(draftTag, key ?? NewKey());
        if (templateTag is not null)
        {
            headers["X-Template-If-Match"] = templateTag;
        }

        return browser.SendAsync(HttpMethod.Post, $"{Path(workspaceId)}/{templateId:D}/draft/publish", null, headers: headers);
    }

    /// <summary>T03 archiveTemplate: template <c>If-Match</c>.</summary>
    public Task<HttpResponseMessage> ArchiveAsync(SessionBrowser browser, Guid templateId, string? ifMatch, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, $"{Path(workspaceId)}/{templateId:D}/archive", null, headers: Headers(ifMatch, key ?? NewKey()));

    /// <summary>T03 duplicateTemplate: no <c>If-Match</c>.</summary>
    public Task<HttpResponseMessage> DuplicateAsync(SessionBrowser browser, Guid templateId, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, $"{Path(workspaceId)}/{templateId:D}/duplicate", null, headers: Headers(null, key ?? NewKey()));

    /// <summary>T03: the current template and draft tags, then a real publish as the owner; returns the published version id and its tag.</summary>
    public async Task<(Guid VersionId, string VersionTag)> PublishOwnerAsync(Guid templateId)
    {
        using var template = await GetAsync(Owner.Browser, templateId);
        var (draftId, draftTag, _) = await DraftAsync(templateId);
        using var published = await PublishAsync(Owner.Browser, templateId, draftTag, ETag(template));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        return (draftId, ETag(published));
    }

    /// <summary>T03: the current template tag.</summary>
    public async Task<string> TemplateTagAsync(Guid templateId)
    {
        using var template = await GetAsync(Owner.Browser, templateId);
        Assert.Equal(HttpStatusCode.OK, template.StatusCode);
        return ETag(template);
    }

    private static Dictionary<string, string> Headers(string? ifMatch, string? key)
    {
        var headers = new Dictionary<string, string>();
        if (ifMatch is not null)
        {
            headers["If-Match"] = ifMatch;
        }

        if (key is not null)
        {
            headers["Idempotency-Key"] = key;
        }

        return headers;
    }

    /// <summary>Creates a template as the owner; returns its id and template ETag.</summary>
    public async Task<(Guid Id, string ETag)> TemplateAsync(string name = "Onboarding", string? description = null, params string[] fields)
    {
        using var response = await CreateAsync(Owner.Browser, CreateBody(name, description, fields));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("id").GetGuid(), ETag(response));
    }

    /// <summary>The open draft's id and ETag.</summary>
    public async Task<(Guid Id, string ETag, JsonElement Body)> DraftAsync(Guid templateId)
    {
        using var response = await GetDraftAsync(Owner.Browser, templateId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        return (body.GetProperty("id").GetGuid(), ETag(response), body);
    }

    /// <summary>
    /// Test-only publish simulation (OD-T02-7): the draft becomes published through the administrator connection, with the
    /// name snapshot T03 requires. Kept for the T02 tests that need a published version without exercising publishTemplate.
    /// </summary>
    public async Task PublishDraftAsync(Guid templateId, Guid draftId)
    {
        await TemplateFixtures.PromoteAsync(Db, templateId, draftId); // T03: with the name snapshot
    }

    public static string ETag(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("No ETag.");

    public static Task<JsonElement> JsonAsync(HttpResponseMessage response) => WorkspaceTestKit.JsonAsync(response);

    public static Task<string?> CodeAsync(HttpResponseMessage response) => WorkspaceTestKit.CodeAsync(response);

    public ValueTask DisposeAsync() => Workspaces.DisposeAsync();
}
