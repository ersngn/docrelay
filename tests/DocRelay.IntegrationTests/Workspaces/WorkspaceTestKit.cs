using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>A signed-in synthetic business user: their browser (cookies and CSRF token) and their verified user id.</summary>
internal sealed record SignedInUser(SessionBrowser Browser, Guid UserId, string Email);

/// <summary>
/// W01 end-to-end API kit: the I02 session kit (isolated database, real business sessions, shared key ring) plus hosts with
/// real tenant persistence. Accounts are activated through the HTTP API; nothing is seeded in the workspace schema.
/// </summary>
internal sealed class WorkspaceTestKit : IAsyncDisposable
{
    private readonly List<TestApiHost> _hosts = [];

    private WorkspaceTestKit(SessionTestKit session) => Session = session;

    public SessionTestKit Session { get; }

    public IsolatedDatabase Db => Session.Db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<WorkspaceTestKit> CreateAsync(PostgresFixture fixture, string owner) =>
        new(await SessionTestKit.CreateAsync(fixture, owner));

    public async Task<TestApiHost> StartAsync(IDictionary<string, string?>? overrides = null, Action<IServiceCollection>? afterComposition = null,
        bool generateKeys = true)
    {
        var host = await Session.StartWorkspacesAsync(overrides, afterComposition, generateKeys);
        _hosts.Add(host);
        return host;
    }

    public async Task<SignedInUser> SignedInUserAsync(TestApiHost host)
    {
        var email = await Session.ActivatedAccountAsync(host);
        var browser = await SessionBrowser.OpenAsync(host);
        using (var signIn = await browser.SignInAsync(email))
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        }

        await browser.RefreshCsrfAsync(); // the antiforgery token is bound to the session
        var id = await Admin.ScalarAsync<Guid>(Db, "SELECT id FROM identity.users WHERE normalized_email = upper($1)", email);
        return new SignedInUser(browser, id, email);
    }

    public static Dictionary<string, object?> Body(string name = "Synthetic Studio", string country = "TR", string locale = "tr", string timeZone = "Europe/Istanbul") =>
        new() { ["name"] = name, ["billingCountry"] = country, ["locale"] = locale, ["timeZone"] = timeZone };

    public static Task<HttpResponseMessage> CreateAsync(SessionBrowser browser, string key, object? body = null) =>
        browser.SendAsync(HttpMethod.Post, "/workspaces", body ?? Body(), headers: new Dictionary<string, string> { ["Idempotency-Key"] = key });

    public static string NewKey() => $"w01-{Guid.NewGuid():N}";

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        // Readable more than once: the buffered text is parsed, never the (single-use) stream.
        await response.Content.LoadIntoBufferAsync(Ct);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    public static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    public static async Task<Guid> CreatedIdAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await JsonAsync(response)).GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/workspaces/{id:D}", response.Headers.Location?.OriginalString);
        return id;
    }

    /// <summary>Rows of one logical creation: registry, memberships, settings, outbox events, outbox jobs.</summary>
    public async Task<(long Registry, long Memberships, long Settings, long Events, long Jobs)> RowsOfAsync(Guid workspaceId) =>
        (await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM workspace.workspaces WHERE id = $1", workspaceId),
         await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM workspace.memberships WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM workspace.settings WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM messaging.jobs WHERE workspace_id = $1", workspaceId));

    /// <summary>Moves a pending reservation's lease into the past (the fixture's stand-in for waiting out the lease).</summary>
    public Task ExpireLeaseAsync(Guid userId) =>
        Admin.ExecAsync(Db, "UPDATE workspace.creation_requests SET lease_until = now() - interval '1 second' WHERE user_id = $1 AND status = 'pending'", userId);

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.DisposeAsync();
        }

        await Session.DisposeAsync();
    }
}
