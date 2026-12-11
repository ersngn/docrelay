using System.Net;
using System.Text;
using System.Text.Json;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03 kit for the test-only representative consumer probe (T01 design §5.4): real business sessions, CSRF,
/// authorization and tenant transaction on an isolated PostgreSQL database (the W01 kit). <see cref="Default"/> uses the
/// production composition of the codec; <see cref="CountingAsync"/> starts a host whose codec is wrapped by a counting
/// decorator (TM-82). Synthetic data only.
/// </summary>
internal sealed class RequirementProbeKit : IAsyncDisposable
{
    private RequirementProbeKit(WorkspaceTestKit workspaces, TestApiHost host, SignedInUser owner, Guid workspaceId)
    {
        Workspaces = workspaces;
        Default = host;
        Owner = owner;
        WorkspaceId = workspaceId;
    }

    public WorkspaceTestKit Workspaces { get; }

    public TestApiHost Default { get; }

    public SignedInUser Owner { get; }

    public Guid WorkspaceId { get; }

    public IsolatedDatabase Db => Workspaces.Db;

    public static async Task<RequirementProbeKit> CreateAsync(PostgresFixture fixture, string owner)
    {
        var workspaces = await WorkspaceTestKit.CreateAsync(fixture, owner);
        var host = await workspaces.StartAsync();
        var (user, workspaceId) = await OwnerWithWorkspaceAsync(workspaces, host);
        return new RequirementProbeKit(workspaces, host, user, workspaceId);
    }

    public static async Task<(SignedInUser Owner, Guid WorkspaceId)> OwnerWithWorkspaceAsync(WorkspaceTestKit workspaces, TestApiHost host)
    {
        var user = await workspaces.SignedInUserAsync(host);
        using var created = await WorkspaceTestKit.CreateAsync(user.Browser, WorkspaceTestKit.NewKey());
        return (user, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    /// <summary>A host on the same database whose codec counts every call (and delegates to the production codec).</summary>
    public async Task<(TestApiHost Host, CountingCodec Counter, SignedInUser Owner, Guid WorkspaceId)> CountingAsync(
        Action<IServiceCollection>? more = null)
    {
        var counter = new CountingCodec(new RequirementFieldCodec());
        var host = await Workspaces.StartAsync(afterComposition: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IRequirementFieldCodec>(counter));
            more?.Invoke(services);
        }, generateKeys: false);
        var (owner, workspaceId) = await OwnerWithWorkspaceAsync(Workspaces, host);
        return (host, counter, owner, workspaceId);
    }

    public async Task<SignedInUser> MemberAsync(TestApiHost host, Guid workspaceId, string role)
    {
        var user = await Workspaces.SignedInUserAsync(host);
        await WorkspaceFixtures.AddMemberAsync(Db, workspaceId, user.UserId, role, "active");
        return user;
    }

    public static string Path(Guid workspaceId) => $"/probe/workspaces/{workspaceId:D}/requirement-fields";

    /// <summary>POSTs exact body bytes (default content type application/json).</summary>
    public static Task<HttpResponseMessage> PostAsync(SessionBrowser browser, Guid workspaceId, string body, string contentType = "application/json",
        string? language = null) =>
        browser.SendAsync(HttpMethod.Post, Path(workspaceId), new RawBytes(Encoding.UTF8.GetBytes(body), contentType),
            headers: language is null ? null : new Dictionary<string, string> { ["Accept-Language"] = language });

    public static Task<HttpResponseMessage> PostBytesAsync(SessionBrowser browser, Guid workspaceId, byte[] body, string contentType = "application/json") =>
        browser.SendAsync(HttpMethod.Post, Path(workspaceId), new RawBytes(body, contentType));

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();

    public static async Task<(HttpStatusCode Status, string? Code, (string Field, string Code)[] Errors)> ProblemAsync(HttpResponseMessage response)
    {
        var json = await JsonAsync(response);
        var errors = json.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Array
            ? e.EnumerateArray().Select(static x => (x.GetProperty("field").GetString()!, x.GetProperty("code").GetString()!)).ToArray()
            : [];
        return (response.StatusCode, json.TryGetProperty("code", out var c) ? c.GetString() : null, errors);
    }

    public ValueTask DisposeAsync() => Workspaces.DisposeAsync();
}

/// <summary>A codec decorator that counts calls (TM-82): rejected requests must never reach the codec.</summary>
internal sealed class CountingCodec(IRequirementFieldCodec inner) : IRequirementFieldCodec
{
    private int _parseLists;

    public int ParseLists => Volatile.Read(ref _parseLists);

    public RequirementFieldListOutcome ParseList(ReadOnlyMemory<byte> utf8FieldsArrayJson, string pathPrefix, int maxProblems)
    {
        Interlocked.Increment(ref _parseLists);
        return inner.ParseList(utf8FieldsArrayJson, pathPrefix, maxProblems);
    }

    public StoredRequirementConfigOutcome ReadStoredConfig(string typeWireValue, int configVersion, string configJson) =>
        inner.ReadStoredConfig(typeWireValue, configVersion, configJson);

    public StoredRequirementFieldOutcome ReadStoredField(StoredRequirementFieldColumns row) => inner.ReadStoredField(row);

    public StoredRequirementFieldListOutcome ReadStoredFieldList(string canonicalFieldsArrayJson, int configVersion) =>
        inner.ReadStoredFieldList(canonicalFieldsArrayJson, configVersion);
}
