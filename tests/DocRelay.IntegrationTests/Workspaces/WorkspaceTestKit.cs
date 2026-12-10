using System.Net;
using System.Text.Json;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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
        bool generateKeys = true, bool durableIdempotency = false)
    {
        var host = await Session.StartWorkspacesAsync(overrides, afterComposition, generateKeys, durableIdempotency);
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

    public static Task<HttpResponseMessage> CreateAsync(SessionBrowser browser, string key, object? body = null, CancellationToken? cancellation = null) =>
        browser.SendAsync(HttpMethod.Post, "/workspaces", body ?? Body(), headers: new Dictionary<string, string> { ["Idempotency-Key"] = key }, cancellation: cancellation);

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

    /// <summary>
    /// TX-17: exactly the durable effects of ONE logical creation, after any number of replays: one registry row, one active
    /// Owner membership of the creator, one settings row, one WorkspaceCreated v1 and one AuditRequested v1 outbox row (both
    /// correlated to the one reservation and naming this workspace and actor), one publish job per event and one dispatch
    /// pointer per job.
    /// </summary>
    public async Task AssertOneLogicalCreationAsync(Guid workspaceId, Guid ownerId)
    {
        Assert.Equal((1L, 1L, 1L, 2L, 2L), await RowsOfAsync(workspaceId));
        Assert.Equal($"owner|active|{ownerId}", await Admin.ScalarAsync<string>(Db,
            "SELECT role || '|' || status || '|' || user_id FROM workspace.memberships WHERE workspace_id = $1", workspaceId));
        Assert.Equal(["audit.audit_requested|1", "workspaces.workspace_created|1"], await Admin.ColumnAsync<string>(Db,
            "SELECT event_type || '|' || schema_version FROM messaging.outbox_messages WHERE workspace_id = $1 ORDER BY event_type", workspaceId));
        Assert.Equal(1L, await Admin.ScalarAsync<long>(Db, """
            SELECT count(DISTINCT m.correlation_id) FROM messaging.outbox_messages m
            JOIN workspace.creation_requests r ON r.id = m.correlation_id AND r.created_workspace_id = m.workspace_id
            WHERE m.workspace_id = $1
            """, workspaceId));
        Assert.Equal(2L, await Admin.ScalarAsync<long>(Db, """
            SELECT count(*) FROM messaging.outbox_messages
            WHERE workspace_id = $1 AND payload->>'workspaceId' = $1::text
              AND coalesce(payload->>'ownerUserId', payload->>'actorUserId') = $2::text
            """, workspaceId, ownerId));
        Assert.Equal(["outbox.publish|1", "outbox.publish|1"], await Admin.ColumnAsync<string>(Db, """
            SELECT j.job_type || '|' || (SELECT count(*) FROM messaging.dispatch_queue q WHERE q.job_id = j.id)
            FROM messaging.jobs j JOIN messaging.outbox_messages m ON m.id = j.resource_id
            WHERE j.workspace_id = $1 ORDER BY j.id
            """, workspaceId));
    }

    // ---------- deterministic synchronization (held locks observed in pg_locks; never a timing assumption) ----------

    /// <summary>First key of the bootstrap's two-key advisory lock (CreationReservationStore.LockNamespace, "W01B").</summary>
    public const int BootstrapLockNamespace = 0x57303142;

    public async Task<NpgsqlConnection> OpenAdminAsync()
    {
        var connection = new NpgsqlConnection(Db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    public static async Task AdvisoryAsync(NpgsqlConnection connection, string function, params int[] keys)
    {
#pragma warning disable CA2100 // test-only constant function names; values are bind parameters
        await using var command = new NpgsqlCommand($"SELECT {function}({string.Join(", ", keys.Select((_, i) => $"${i + 1}"))})", connection);
#pragma warning restore CA2100
        foreach (var key in keys)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = key });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Waits until at least <paramref name="count"/> sessions (of <paramref name="role"/>, if given) wait on a lock of the type.</summary>
    public async Task WaitForLockWaitersAsync(string lockType, int count, string? role = null)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            if (await LockWaitersAsync(lockType, role) >= count)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"fewer than {count} sessions ever waited on a {lockType} lock");
    }

    public Task<long> LockWaitersAsync(string lockType, string? role = null) => Admin.ScalarAsync<long>(Db, """
        SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
        WHERE NOT l.granted AND l.locktype = $1 AND a.datname = current_database() AND ($2 = '' OR a.usename = $2)
        """, lockType, role ?? "");

    /// <summary>The bootstrap's per-user lock key (CreationReservationStore.UserLockKey): SHA-256 of the big-endian id, first 4 bytes.</summary>
    public static int UserLockKey(Guid userId)
    {
        Span<byte> id = stackalloc byte[16];
        userId.TryWriteBytes(id, bigEndian: true, out _);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(System.Security.Cryptography.SHA256.HashData(id));
    }

    /// <summary>The database clock as the administrator reads it now.</summary>
    public static async Task<DateTimeOffset> ClockAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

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
