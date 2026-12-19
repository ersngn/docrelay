using System.Net;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Npgsql;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceSettingsKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W02-T01 concurrency rows of the approved matrix (design W02.md §5.2, §5.3, §8; ADR-023 decision 5): RC-1, RC-2, LK-1, LK-2,
/// LK-3, ST-7, CN-1. Every wait is observed in <c>pg_stat_activity</c>/<c>pg_blocking_pids</c> with administrator gates that
/// hold a competing lock (never assumed from timing). The API runs as <c>docrelay_app</c> on PostgreSQL 17.8; the gates never
/// become the deadlock victim (their <c>deadlock_timeout</c> is 10 min, the API session's the database default).
/// </summary>
public sealed class WorkspaceSettingsConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    // ADR-023 decision 5: every registry lock is FOR NO KEY UPDATE (FOR UPDATE would also block the KEY SHARE of every child
    // insert, including each audited write's outbox row). The gates simulate a writer or an ownership transfer in that mode.
    private const string LockRegistry = "SELECT 1 FROM workspace.workspaces WHERE id = $1 FOR NO KEY UPDATE";
    private const string LockSettings = "SELECT 1 FROM workspace.settings WHERE workspace_id = $1 FOR UPDATE";
    private const string LockMembership = "SELECT 1 FROM workspace.memberships WHERE workspace_id = $1 AND user_id = $2 FOR UPDATE";

    private WorkspaceSettingsKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceSettingsKit.CreateAsync(fixture, nameof(WorkspaceSettingsConcurrencyTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    /// <summary>RC-1: an Admin demoted while the request is in flight never writes (the in-transaction re-check on the locked row).</summary>
    [Fact]
    public async Task RC_1_an_admin_demoted_after_authorization_is_403_and_nothing_is_written()
    {
        var admin = await _kit.MemberAsync("admin");
        var tag = await _kit.TagAsync(admin.Browser);
        var settingsTag = await _kit.SettingsTagAsync(admin.Browser);
        var before = await _kit.StateAsync();
        foreach (var settings in new[] { false, true })
        {
            // The demotion holds the membership row; the authorizer's directory read still sees "admin" (committed), the
            // handler's FOR SHARE waits for the demotion and then reads "member".
            await using var demotion = await GateAsync("UPDATE workspace.memberships SET role = 'member', version = version + 1 WHERE workspace_id = $1 AND user_id = $2",
                _kit.WorkspaceId, admin.UserId);
            var request = settings
                ? _kit.PatchSettingsAsync(admin.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, settingsTag)
                : _kit.PatchAsync(admin.Browser, new Dictionary<string, object?> { ["name"] = "Demoted write" }, tag);
            await WaitBlockedByAsync(await BlockedAppPidAsync(), await demotion.PidAsync());
            await demotion.CommitAsync();
            using var response = await request;
            Assert.Equal((HttpStatusCode.Forbidden, "FORBIDDEN"), (response.StatusCode, await CodeAsync(response)));
            await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET role = 'admin', version = version + 1 WHERE workspace_id = $1 AND user_id = $2", _kit.WorkspaceId, admin.UserId);
        }

        var after = await _kit.StateAsync();
        Assert.Equal((before["registry"], before["settings"], before["outbox"]), (after["registry"], after["settings"], after["outbox"]));
    }

    /// <summary>RC-2: a demotion issued while a write holds its locks waits until the write commits.</summary>
    [Fact]
    public async Task RC_2_a_demotion_waits_for_a_write_that_holds_the_membership_share_lock()
    {
        var admin = await _kit.MemberAsync("admin");
        await using var gate = await GateAsync(LockSettings, _kit.WorkspaceId);
        var request = _kit.PatchSettingsAsync(admin.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
            await _kit.SettingsTagAsync(admin.Browser));
        var requestPid = await BlockedAppPidAsync(); // holds FOR SHARE on its membership, waits at the settings lock (RS-49)

        await using var demotion = await GateAsync("");
        var demotionPid = await demotion.PidAsync();
        var demote = demotion.ExecAsync("UPDATE workspace.memberships SET role = 'member' WHERE workspace_id = $1 AND user_id = $2", _kit.WorkspaceId, admin.UserId);
        await WaitBlockedByAsync(demotionPid, requestPid);

        await gate.RollbackAsync();
        using (var response = await request)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); // committed before the demotion could
        }

        Assert.Equal(1, await demote);
        await demotion.CommitAsync();
        Assert.Equal("email_otp", await Admin.ScalarAsync<string>(_kit.Db, "SELECT default_access_policy FROM workspace.settings WHERE workspace_id = $1", _kit.WorkspaceId));
    }

    /// <summary>
    /// LK-1: an ownership transfer locks the registry, then updates a membership (Database Design; ADR-023 decision 5). An
    /// updateWorkspace waiting on the registry holds no membership lock yet, so the transfer completes and the update sees the
    /// changed membership version (412), never a deadlock.
    /// </summary>
    [Fact]
    public async Task LK_1_update_workspace_and_a_transfer_order_never_deadlock()
    {
        var tag = await _kit.TagAsync(_kit.Owner.Browser);
        await using var transfer = await GateAsync(LockRegistry, _kit.WorkspaceId);
        var request = _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "During transfer" }, tag);
        await WaitBlockedByAsync(await BlockedAppPidAsync(), await transfer.PidAsync());

        Assert.Equal(1, await transfer.ExecAsync("UPDATE workspace.memberships SET version = version + 1 WHERE workspace_id = $1 AND user_id = $2",
            _kit.WorkspaceId, _kit.Owner.UserId)); // never waits for the API
        await transfer.CommitAsync();
        using var response = await request;
        Assert.Equal((HttpStatusCode.PreconditionFailed, "VERSION_MISMATCH"), (response.StatusCode, await CodeAsync(response)));
    }

    /// <summary>LK-2: the registry lock of updateWorkspace (FOR NO KEY UPDATE) does not block child inserts (KEY SHARE).</summary>
    [Fact]
    public async Task LK_2_a_held_registry_lock_does_not_block_a_tenant_insert()
    {
        var admin = await _kit.MemberAsync("admin");
        // updateWorkspace takes the registry (RS-47) and then waits at the owner's membership (RS-48), holding the registry lock.
        await using var gate = await GateAsync(LockMembership, _kit.WorkspaceId, _kit.Owner.UserId);
        var request = _kit.PatchAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["name"] = "Holding" }, await _kit.TagAsync(_kit.Owner.Browser));
        var requestPid = await BlockedAppPidAsync();
        Assert.True(await Admin.ScalarAsync<bool>(_kit.Db, """
            SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_class c ON c.oid = l.relation
                           WHERE l.pid = $1 AND c.relname = 'workspaces' AND l.mode = 'RowShareLock' AND l.granted)
            """, requestPid), "the request holds its registry row lock");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using (var contact = await admin.Browser.SendAsync(HttpMethod.Post, $"{_kit.Path()}/contacts",
                   new Dictionary<string, object?> { ["type"] = "person", ["displayName"] = "Lock Probe", ["email"] = "probe@example.test", ["locale"] = "en" },
                   headers: new Dictionary<string, string> { ["Idempotency-Key"] = $"w02-{Guid.NewGuid():N}" }, cancellation: timeout.Token))
        {
            Assert.Equal(HttpStatusCode.Created, contact.StatusCode); // its foreign-key KEY SHARE on the registry row is not blocked
        }

        await gate.RollbackAsync();
        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>LK-3: the settings path never locks the registry, so it neither waits behind a registry lock nor joins a cycle.</summary>
    [Fact]
    public async Task LK_3_a_settings_write_completes_while_the_registry_row_is_locked()
    {
        var tag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        await using var transfer = await GateAsync(LockRegistry, _kit.WorkspaceId); // a FOR SHARE on the registry would wait behind it
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using (var response = await _kit.Owner.Browser.SendAsync(HttpMethod.Patch, _kit.SettingsPath(),
                   new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, headers: new Dictionary<string, string> { ["If-Match"] = tag },
                   cancellation: timeout.Token))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // The transfer can still change the membership: the settings write's share lock is gone with its commit.
        Assert.Equal(1, await transfer.ExecAsync("UPDATE workspace.memberships SET version = version + 1 WHERE workspace_id = $1 AND user_id = $2",
            _kit.WorkspaceId, _kit.Owner.UserId));
        await transfer.CommitAsync();
    }

    /// <summary>ST-7: N writers with one tag behind a held lock: exactly one wins, the others are 412; one version step, one audit.</summary>
    [Fact]
    public async Task ST_7_many_writers_with_one_tag_leave_exactly_one_winner()
    {
        const int Writers = 4;
        // Standards §14: across application instances (a replica on the same key ring and database), not one host.
        var replica = await _kit.Workspaces.StartAsync(generateKeys: false, durableIdempotency: true);
        var browsers = new[] { _kit.Owner.Browser, _kit.Owner.Browser.On(replica) };
        var settingsTag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        var workspaceTag = await _kit.TagAsync(_kit.Owner.Browser);
        foreach (var settings in new[] { true, false })
        {
            await using var gate = await GateAsync(settings ? LockSettings : LockRegistry, _kit.WorkspaceId);
            var requests = Enumerable.Range(0, Writers).Select(i => settings
                    ? _kit.PatchSettingsAsync(browsers[i % 2], new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, settingsTag) // never the current value (no no-op)
                    : _kit.PatchAsync(browsers[i % 2], new Dictionary<string, object?> { ["name"] = $"Writer {i}" }, workspaceTag))
                .ToList();
            await BlockedAppPidAsync(Writers);
            await gate.RollbackAsync();
            var statuses = new List<HttpStatusCode>();
            foreach (var request in requests)
            {
                using var response = await request;
                statuses.Add(response.StatusCode);
            }

            Assert.Equal(1, statuses.Count(static s => s == HttpStatusCode.OK));
            Assert.Equal(Writers - 1, statuses.Count(static s => s == HttpStatusCode.PreconditionFailed));
        }

        Assert.Equal(2L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT version FROM workspace.settings WHERE workspace_id = $1", _kit.WorkspaceId));
        Assert.Equal(2L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT version FROM workspace.workspaces WHERE id = $1", _kit.WorkspaceId));
        Assert.Equal(["workspace.settings_updated", "workspace.updated"], await _kit.AuditActionsAsync());
    }

    /// <summary>CN-1: a request cancelled while waiting for a lock rolls back, releases everything and changes nothing.</summary>
    [Fact]
    public async Task CN_1_a_request_cancelled_while_waiting_leaves_no_lock_transaction_or_change_behind()
    {
        var tag = await _kit.SettingsTagAsync(_kit.Owner.Browser);
        var before = await _kit.StateAsync();
        await using var gate = await GateAsync(LockSettings, _kit.WorkspaceId);
        using var abort = new CancellationTokenSource();
        var request = _kit.Owner.Browser.SendAsync(HttpMethod.Patch, _kit.SettingsPath(), new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" },
            headers: new Dictionary<string, string> { ["If-Match"] = tag }, cancellation: abort.Token);
        await BlockedAppPidAsync();
        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await gate.RollbackAsync();

        for (var attempt = 0; attempt < 200 && await StuckAsync() > 0; attempt++)
        {
            await Task.Delay(25, Ct);
        }

        Assert.Equal(0L, await StuckAsync());
        Assert.Equal(before, await _kit.StateAsync());
        using var next = await _kit.PatchSettingsAsync(_kit.Owner.Browser, new Dictionary<string, object?> { ["defaultAccessPolicy"] = "email_otp" }, tag);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode); // the cancelled request changed nothing; its tag is still current

        Task<long> StuckAsync() => Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND usename = 'docrelay_app' AND (state LIKE 'idle in transaction%' OR wait_event_type = 'Lock')
            """);
    }

    // ---------- gates ----------

    /// <summary>An administrator transaction that takes a competing lock and stays open until the test ends it.</summary>
    private sealed class Gate(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async Task<int> PidAsync()
        {
            await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", connection, transaction);
            return (int)(await command.ExecuteScalarAsync(Ct))!;
        }

        public async Task<int> ExecAsync(string sql, params object[] values)
        {
#pragma warning disable CA2100 // test-only constant statements; values are bind parameters
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            return await command.ExecuteNonQueryAsync(Ct);
        }

        public Task CommitAsync() => transaction.CommitAsync(Ct);

        public Task RollbackAsync() => transaction.RollbackAsync(Ct);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private async Task<Gate> GateAsync(string sql, params object[] values)
    {
        var connection = await _kit.OpenAdminAsync();
        var transaction = await connection.BeginTransactionAsync(Ct);
        var gate = new Gate(connection, transaction);
        await gate.ExecAsync("SET LOCAL deadlock_timeout = '10min'");
        if (sql.Length > 0)
        {
            await gate.ExecAsync(sql, values);
        }

        return gate;
    }

    /// <summary>The pid of the first API (<c>docrelay_app</c>) session waiting on a lock, once <paramref name="count"/> are.</summary>
    private async Task<int> BlockedAppPidAsync(int count = 1)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            var pids = await Admin.ColumnAsync<int>(_kit.Db, """
                SELECT pid FROM pg_stat_activity
                WHERE datname = current_database() AND usename = 'docrelay_app' AND wait_event_type = 'Lock' ORDER BY backend_start, pid
                """);
            if (pids.Count >= count)
            {
                return pids[0];
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"fewer than {count} API sessions ever waited on a lock");
        return 0;
    }

    private async Task WaitBlockedByAsync(int waiterPid, int holderPid)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            if (await Admin.ScalarAsync<bool>(_kit.Db, "SELECT $2 = ANY(pg_blocking_pids($1))", waiterPid, holderPid))
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"backend {waiterPid} was never blocked by {holderPid}");
    }
}
