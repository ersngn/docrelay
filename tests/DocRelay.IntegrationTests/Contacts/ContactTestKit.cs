using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// C01 API kit: the W01 kit (real business sessions, real control-plane and tenant persistence on PostgreSQL) plus a workspace
/// created through the API by its owner. Other roles are added as memberships by the administrator fixture (W03 invitations do
/// not exist yet). All data is synthetic (<c>@example.test</c>).
/// </summary>
internal sealed class ContactTestKit : IAsyncDisposable
{
    private ContactTestKit(WorkspaceTestKit workspaces, TestApiHost host, SignedInUser owner, Guid workspaceId)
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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ContactTestKit> CreateAsync(
        PostgresFixture fixture, string owner, IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null)
    {
        var workspaces = await WorkspaceTestKit.CreateAsync(fixture, owner);
        var host = await workspaces.StartAsync(overrides, afterComposition, durableIdempotency: true);
        var signedIn = await workspaces.SignedInUserAsync(host);
        using var created = await WorkspaceTestKit.CreateAsync(signedIn.Browser, WorkspaceTestKit.NewKey());
        var workspaceId = await WorkspaceTestKit.CreatedIdAsync(created);
        return new ContactTestKit(workspaces, host, signedIn, workspaceId);
    }

    /// <summary>A second signed-in user with a membership in <paramref name="workspaceId"/> (default: this kit's workspace).</summary>
    public async Task<SignedInUser> MemberAsync(string role, string status = "active", Guid? workspaceId = null)
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        await WorkspaceFixtures.AddMemberAsync(Db, workspaceId ?? WorkspaceId, user.UserId, role, status);
        return user;
    }

    /// <summary>A second workspace owned by a new user (for cross-workspace tests).</summary>
    public async Task<(SignedInUser Owner, Guid WorkspaceId)> OtherWorkspaceAsync()
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        using var created = await WorkspaceTestKit.CreateAsync(user.Browser, WorkspaceTestKit.NewKey());
        return (user, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    public static string NewKey() => $"c01-{Guid.NewGuid():N}";

    public static Dictionary<string, object?> Body(
        string email = "ayse@example.test", string displayName = "Ayşe Yılmaz", string type = "person", string locale = "tr", string? externalRef = null)
    {
        var body = new Dictionary<string, object?> { ["type"] = type, ["displayName"] = displayName, ["email"] = email, ["locale"] = locale };
        if (externalRef is not null)
        {
            body["externalRef"] = externalRef;
        }

        return body;
    }

    public string Path(Guid? workspaceId = null) => $"/workspaces/{workspaceId ?? WorkspaceId:D}/contacts";

    public Task<HttpResponseMessage> CreateAsync(SessionBrowser browser, object body, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, Path(workspaceId), body, headers: new Dictionary<string, string> { ["Idempotency-Key"] = key ?? NewKey() });

    public Task<HttpResponseMessage> GetAsync(SessionBrowser browser, Guid contactId, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, $"{Path(workspaceId)}/{contactId:D}", null);

    public Task<HttpResponseMessage> ListAsync(SessionBrowser browser, string query = "", Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, Path(workspaceId) + query, null);

    public Task<HttpResponseMessage> PatchAsync(SessionBrowser browser, Guid contactId, object body, string? ifMatch, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Patch, $"{Path(workspaceId)}/{contactId:D}", body, headers: IfMatch(ifMatch));

    public Task<HttpResponseMessage> ArchiveAsync(SessionBrowser browser, Guid contactId, string? ifMatch, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, $"{Path(workspaceId)}/{contactId:D}/archive", null, headers: IfMatch(ifMatch, key ?? NewKey()));

    public Task<HttpResponseMessage> RestoreAsync(SessionBrowser browser, Guid contactId, string? ifMatch, string? key = null, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Post, $"{Path(workspaceId)}/{contactId:D}/restore", null, headers: IfMatch(ifMatch, key ?? NewKey()));

    private static Dictionary<string, string> IfMatch(string? ifMatch, string? key = null)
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

    /// <summary>Creates a contact as the owner and returns its id and ETag.</summary>
    public async Task<(Guid Id, string ETag)> ContactAsync(string email = "ayse@example.test", string displayName = "Ayşe Yılmaz", string? externalRef = null)
    {
        using var response = await CreateAsync(Owner.Browser, Body(email: email, displayName: displayName, externalRef: externalRef));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await JsonAsync(response)).GetProperty("id").GetGuid(), ETag(response));
    }

    public static string ETag(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("No ETag.");

    public static Task<JsonElement> JsonAsync(HttpResponseMessage response) => WorkspaceTestKit.JsonAsync(response);

    public static Task<string?> CodeAsync(HttpResponseMessage response) => WorkspaceTestKit.CodeAsync(response);

    /// <summary>Durable effects for one workspace: contact rows, contact audit intents, idempotency rows.</summary>
    public async Task<(long Contacts, long Audits, long Keys)> EffectsAsync(Guid? workspaceId = null)
    {
        var id = workspaceId ?? WorkspaceId;
        return (await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM contacts.contacts WHERE workspace_id = $1", id),
            await Admin.ScalarAsync<long>(Db,
                "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1 AND payload->>'action' LIKE 'contact.%'", id),
            await Admin.ScalarAsync<long>(Db,
                "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1 AND operation LIKE '%Contact'", id));
    }

    public Task<List<string>> AuditActionsAsync(Guid contactId) => Admin.ColumnAsync<string>(Db, """
        SELECT payload->>'action' FROM messaging.outbox_messages
        WHERE workspace_id = $1 AND payload->>'resourceId' = $2::text ORDER BY id
        """, WorkspaceId, contactId);

    public Task<long> VersionAsync(Guid contactId) =>
        Admin.ScalarAsync<long>(Db, "SELECT version FROM contacts.contacts WHERE id = $1", contactId);

    public async Task<NpgsqlConnection> OpenAdminAsync() => await Workspaces.OpenAdminAsync();

    public ValueTask DisposeAsync() => Workspaces.DisposeAsync();
}
