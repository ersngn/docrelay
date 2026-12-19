using System.Net;
using System.Text;
using System.Text.Json;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W02 API kit (design W02.md §8): the W01 kit (real business sessions, real control-plane and tenant persistence on
/// PostgreSQL) plus a workspace created through the API by its owner. Other roles are memberships added by the administrator
/// fixture (W03 invitations do not exist yet). Synthetic data only (<c>@example.test</c>).
/// </summary>
internal sealed class WorkspaceSettingsKit : IAsyncDisposable
{
    private WorkspaceSettingsKit(WorkspaceTestKit workspaces, TestApiHost host, SignedInUser owner, Guid workspaceId)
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

    public static async Task<WorkspaceSettingsKit> CreateAsync(
        PostgresFixture fixture, string owner, IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null)
    {
        var workspaces = await WorkspaceTestKit.CreateAsync(fixture, owner);
        var host = await workspaces.StartAsync(overrides, afterComposition, durableIdempotency: true);
        var signedIn = await workspaces.SignedInUserAsync(host);
        using var created = await WorkspaceTestKit.CreateAsync(signedIn.Browser, WorkspaceTestKit.NewKey());
        return new WorkspaceSettingsKit(workspaces, host, signedIn, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    /// <summary>A second signed-in user with a membership in <paramref name="workspaceId"/> (default: this kit's workspace).</summary>
    public async Task<SignedInUser> MemberAsync(string role, string status = "active", Guid? workspaceId = null)
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        await WorkspaceFixtures.AddMemberAsync(Db, workspaceId ?? WorkspaceId, user.UserId, role, status);
        return user;
    }

    /// <summary>A second workspace owned by a new user.</summary>
    public async Task<(SignedInUser Owner, Guid WorkspaceId)> OtherWorkspaceAsync()
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        using var created = await WorkspaceTestKit.CreateAsync(user.Browser, WorkspaceTestKit.NewKey());
        return (user, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    public string Path(Guid? workspaceId = null) => $"/workspaces/{workspaceId ?? WorkspaceId:D}";

    public string SettingsPath(Guid? workspaceId = null) => Path(workspaceId) + "/settings";

    public Task<HttpResponseMessage> GetAsync(SessionBrowser browser, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, Path(workspaceId), null);

    public Task<HttpResponseMessage> PatchAsync(SessionBrowser browser, object body, string? ifMatch, Guid? workspaceId = null, bool withCsrf = true) =>
        browser.SendAsync(HttpMethod.Patch, Path(workspaceId), body, withCsrf, headers: IfMatch(ifMatch));

    public Task<HttpResponseMessage> GetSettingsAsync(SessionBrowser browser, Guid? workspaceId = null) =>
        browser.SendAsync(HttpMethod.Get, SettingsPath(workspaceId), null);

    public Task<HttpResponseMessage> PatchSettingsAsync(SessionBrowser browser, object body, string? ifMatch, Guid? workspaceId = null, bool withCsrf = true) =>
        browser.SendAsync(HttpMethod.Patch, SettingsPath(workspaceId), body, withCsrf, headers: IfMatch(ifMatch));

    /// <summary>A raw JSON body (for duplicate members and other shapes a serializer cannot produce).</summary>
    public static RawBytes Raw(string json) => new(Encoding.UTF8.GetBytes(json));

    private static Dictionary<string, string> IfMatch(string? ifMatch) =>
        ifMatch is null ? [] : new Dictionary<string, string> { ["If-Match"] = ifMatch };

    /// <summary>The caller's current workspace tag.</summary>
    public async Task<string> TagAsync(SessionBrowser browser, Guid? workspaceId = null)
    {
        using var response = await GetAsync(browser, workspaceId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ETag(response);
    }

    /// <summary>The current settings tag.</summary>
    public async Task<string> SettingsTagAsync(SessionBrowser browser, Guid? workspaceId = null)
    {
        using var response = await GetSettingsAsync(browser, workspaceId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ETag(response);
    }

    public static string ETag(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("No ETag.");

    public static Task<JsonElement> JsonAsync(HttpResponseMessage response) => WorkspaceTestKit.JsonAsync(response);

    public static Task<string?> CodeAsync(HttpResponseMessage response) => WorkspaceTestKit.CodeAsync(response);

    /// <summary>The first field error of a problem response as <c>field:code</c>.</summary>
    public static async Task<string> FieldErrorAsync(HttpResponseMessage response)
    {
        var errors = (await JsonAsync(response)).GetProperty("errors");
        var first = errors.EnumerateArray().First();
        return $"{first.GetProperty("field").GetString()}:{first.GetProperty("code").GetString()}";
    }

    /// <summary>
    /// Every workspace-schema row of this workspace as text, plus its outbox rows: the write-set fingerprint (criterion 2).
    /// </summary>
    public async Task<Dictionary<string, string>> StateAsync(Guid? workspaceId = null)
    {
        var id = workspaceId ?? WorkspaceId;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["registry"] = await Admin.ScalarAsync<string>(Db, "SELECT row_to_json(w)::text FROM workspace.workspaces w WHERE id = $1", id),
            ["memberships"] = await Admin.ScalarAsync<string>(Db,
                "SELECT coalesce(string_agg(row_to_json(m)::text, ';' ORDER BY m.id), '') FROM workspace.memberships m WHERE workspace_id = $1", id),
            ["settings"] = await Admin.ScalarAsync<string>(Db, "SELECT coalesce((SELECT row_to_json(s)::text FROM workspace.settings s WHERE workspace_id = $1), '')", id),
            ["outbox"] = (await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1", id)).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>The audit actions of this workspace's W02 writes, in order.</summary>
    public Task<List<string>> AuditActionsAsync() => Admin.ColumnAsync<string>(Db, """
        SELECT payload->>'action' FROM messaging.outbox_messages
        WHERE workspace_id = $1 AND payload->>'action' IN ('workspace.updated', 'workspace.settings_updated') ORDER BY id
        """, WorkspaceId);

    public async Task<NpgsqlConnection> OpenAdminAsync() => await Workspaces.OpenAdminAsync();

    public ValueTask DisposeAsync() => Workspaces.DisposeAsync();
}
