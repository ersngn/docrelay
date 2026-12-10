using System.Diagnostics;
using System.Net;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W01 bootstrap faults, contention and pool hygiene on PostgreSQL 17.8 through the real API pipeline (design §12.2: B9, B11,
/// TX-05, TX-11, TX-13). Faults are real: test-only administrator-owned triggers raise or wait inside a statement or inside
/// COMMIT, a byte-transparent TCP relay loses the answer to an applied COMMIT, and the HTTP request itself is aborted. Every
/// interleaving is gated by an advisory lock the test holds and observed in <c>pg_locks</c>; the only delays are measured holds.
/// </summary>
public sealed class WorkspaceBootstrapFaultTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int Gate = 770_002;
    private WorkspaceTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceBootstrapFaultTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    // ---------- B9: cross-user control-pool contention ----------

    /// <summary>
    /// B9 (bounded local contention test, not a load certification). The API's pinned control pool (10 connections, a 5 s
    /// pool wait) is shared by phase A, phase C and every session check. (1) User A sends 16 creations at once while user B
    /// checks its session 16 times: every check answers 200 within the pool wait. (2) Worst case within the bound: user C's
    /// bootstrap lock is held by the test for 2 s (standing in for a slow phase A holder) while C sends 16 creations, so all 10
    /// control connections wait on C's lock; B's session check then waits for a pool slot, is served after the hold, and still
    /// answers 200 within the pool wait. The measured times are written to the test output.
    /// </summary>
    [Fact]
    public async Task B9_one_users_parallel_creations_never_push_another_users_session_check_past_the_pool_wait()
    {
        var host = await _kit.StartAsync();
        var limits = host.Services.GetRequiredService<HostDatabaseLimits>();
        Assert.Same(HostDatabaseLimits.Api, limits); // the production API sizes, unchanged
        Assert.Equal(10, limits.ControlPoolSize);
        var poolWait = DataSourceLimits.Pinned(limits.ControlPoolSize).ConnectTimeout;
        Assert.Equal(TimeSpan.FromSeconds(5), poolWait);
        var a = await _kit.SignedInUserAsync(host);
        var b = await _kit.SignedInUserAsync(host);
        var c = await _kit.SignedInUserAsync(host);

        // (1) Natural interleaving.
        var creations = Enumerable.Range(0, 16).Select(_ => CreateAsync(a.Browser, NewKey())).ToList();
        var checks = Enumerable.Range(0, 16).Select(_ => SessionCheckAsync(b)).ToList();
        var created = await Task.WhenAll(creations);
        var timings = await Task.WhenAll(checks);
        Assert.All(created, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.TooManyRequests }));
        Assert.Equal(10, created.Count(static r => r.StatusCode == HttpStatusCode.Created)); // D-7 limit, exact
        foreach (var response in created)
        {
            response.Dispose();
        }

        Assert.All(timings, t => Assert.Equal(HttpStatusCode.OK, t.Status));
        var naturalMax = timings.Max(static t => t.Elapsed);
        Assert.True(naturalMax < poolWait, $"slowest session check {naturalMax.TotalMilliseconds:F0} ms");

        // (2) Every control connection waits on user C's bootstrap lock.
        var hold = TimeSpan.FromSeconds(2);
        await using var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", BootstrapLockNamespace, UserLockKey(c.UserId));
        var blocked = Enumerable.Range(0, 16).Select(_ => CreateAsync(c.Browser, NewKey())).ToList();
        await _kit.WaitForLockWaitersAsync("advisory", limits.ControlPoolSize, "docrelay_control");
        Assert.Equal(limits.ControlPoolSize, (int)await _kit.LockWaitersAsync("advisory", "docrelay_control")); // the pool is exhausted
        var check = SessionCheckAsync(b);
        await Task.Delay(hold, Ct);
        Assert.False(check.IsCompleted, "the session check did not need a control connection");
        await AdvisoryAsync(admin, "pg_advisory_unlock", BootstrapLockNamespace, UserLockKey(c.UserId));
        var contended = await check;
        foreach (var response in await Task.WhenAll(blocked))
        {
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.TooManyRequests });
            response.Dispose();
        }

        Assert.Equal(HttpStatusCode.OK, contended.Status);
        Assert.True(contended.Elapsed >= hold - TimeSpan.FromMilliseconds(100), $"{contended.Elapsed.TotalMilliseconds:F0} ms");
        Assert.True(contended.Elapsed < poolWait, $"session check under an exhausted pool took {contended.Elapsed.TotalMilliseconds:F0} ms");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"B9: control pool {limits.ControlPoolSize}, pool wait {poolWait.TotalSeconds:F0} s; natural: slowest of 16 checks {naturalMax.TotalMilliseconds:F0} ms; " +
            $"exhausted pool, {hold.TotalSeconds:F0} s lock hold: check served after {contended.Elapsed.TotalMilliseconds:F0} ms");
    }

    // ---------- B11: statement timeout on the registry arbiter ----------

    /// <summary>
    /// B11: a takeover's registry insert waits on the uncommitted row of an earlier attempt whose COMMIT is held past the
    /// runtime statement timeout (15 s). PostgreSQL ends the insert with 57014; the takeover answers 500 (never 409
    /// OPERATION_IN_PROGRESS) and writes nothing; the reservation is not completed by it. The held attempt then commits (201),
    /// its fenced phase C misses (the takeover replaced the lease token), and the next same-key request repairs and replays.
    /// </summary>
    [Fact]
    public async Task B11_a_registry_insert_blocked_past_the_statement_timeout_is_57014_and_500_never_409()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        await InstallCommitGateAsync("workspace.settings");
        await using var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", Gate);
        var first = CreateAsync(owner.Browser, key);
        await _kit.WaitForLockWaitersAsync("advisory", 1, "docrelay_app"); // the first attempt holds its registry row inside COMMIT
        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);
        await _kit.ExpireLeaseAsync(owner.UserId);
        _kit.Session.Logs.Events.Clear();

        var clock = Stopwatch.StartNew();
        var takeover = CreateAsync(owner.Browser, key);
        await _kit.WaitForLockWaitersAsync("transactionid", 1, "docrelay_app"); // its registry insert waits on the uncommitted key
        using (var timedOut = await takeover)
        {
            clock.Stop();
            Assert.Equal(HttpStatusCode.InternalServerError, timedOut.StatusCode);
            Assert.Equal("INTERNAL_ERROR", await CodeAsync(timedOut)); // never OPERATION_IN_PROGRESS
            Assert.Equal("application/problem+json", timedOut.Content.Headers.ContentType?.MediaType);
            Assert.False(timedOut.Headers.Contains("Retry-After"));
        }

        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(14), $"{clock.Elapsed.TotalSeconds:F1} s"); // the server's 15 s statement timeout
        Assert.Contains(_kit.Session.Logs.Events, static e => Chain(e.Exception).OfType<PostgresException>().Any(static p => p.SqlState == PostgresErrorCodes.QueryCanceled));
        Assert.Equal($"pending|{0}", await Admin.ScalarAsync<string>(_kit.Db, // nothing committed by the takeover, nothing completed
            "SELECT r.status || '|' || (SELECT count(*) FROM workspace.workspaces) FROM workspace.creation_requests r WHERE r.user_id = $1", owner.UserId));

        await AdvisoryAsync(admin, "pg_advisory_unlock", Gate);
        using (var committed = await first)
        {
            Assert.Equal(reserved, await CreatedIdAsync(committed)); // the held attempt's verified commit
        }

        Assert.Equal("pending", await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
        await _kit.AssertOneLogicalCreationAsync(reserved, owner.UserId);
        using var replay = await CreateAsync(owner.Browser, key);
        Assert.Equal(reserved, await CreatedIdAsync(replay));
        Assert.Equal("completed", await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
        await _kit.AssertOneLogicalCreationAsync(reserved, owner.UserId);
    }

    // ---------- TX-05: phase A commit failure ----------

    /// <summary>
    /// TX-05, confirmed rollback: the server rejects phase A's COMMIT (a deferred trigger raises). The reservation does not
    /// exist, no phase B ran, the answer is 500; the same key later creates the workspace normally.
    /// </summary>
    [Fact]
    public async Task TX05_a_rejected_phase_A_commit_reserves_nothing_runs_no_phase_B_and_the_retry_creates()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = "w01-commit-fail-" + Guid.NewGuid().ToString("N");
        await InstallReservationCommitHookAsync();
        _kit.Session.Logs.Events.Clear();

        using (var failed = await CreateAsync(owner.Browser, key))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        // The executor classified it as a COMMIT the server rejected (a definite outcome), never as ambiguous.
        var outcomes = _kit.Session.Logs.Of(EventCapture.ControlOutcome).ToList();
        Assert.Contains(outcomes, static e => e.Fields["Outcome"] == "ServerRejectedCommit" && e.Fields["SqlState"] == "P0001");
        Assert.DoesNotContain(outcomes, static e => e.Fields["Outcome"] == "AmbiguousCommit");
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.creation_requests")); // a confirmed rollback
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.memberships"));
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.settings"));
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "messaging.outbox_messages"));

        await Admin.ExecAsync(_kit.Db, "DROP TRIGGER test_reservation_commit ON workspace.creation_requests");
        using var retried = await CreateAsync(owner.Browser, key);
        var id = await CreatedIdAsync(retried);
        await _kit.AssertOneLogicalCreationAsync(id, owner.UserId);
    }

    /// <summary>
    /// TX-05, ambiguous outcome: phase A's COMMIT is applied by the server but its answer is lost (TCP relay). The request
    /// fails (500, never 201) and runs no phase B. The outcome is not assumed to be a rollback: the reservation exists. The
    /// retry follows the protocol: 409 OPERATION_IN_PROGRESS while the lease is live, then a takeover of the same reserved id.
    /// </summary>
    [Fact]
    public async Task TX05_a_lost_answer_to_an_applied_phase_A_commit_is_never_201_and_the_retry_resolves_the_reservation()
    {
        await using var relay = new TcpRelay(_kit.Db.ControlConnectionString);
        var routed = new NpgsqlConnectionStringBuilder(_kit.Db.ControlConnectionString);
        relay.Route(routed);
        var host = await _kit.StartAsync(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = routed.ConnectionString,
        });
        var owner = await _kit.SignedInUserAsync(host);
        var key = "w01-commit-wait-" + Guid.NewGuid().ToString("N");
        await InstallReservationCommitHookAsync();

        var running = await CommitHold.RunAsync(_kit.Db.AdminConnectionString, Gate, "docrelay_control", () => CreateAsync(owner.Browser, key), (_, _) =>
        {
            relay.WithholdServerToClient(); // the client never receives the COMMIT's answer
            return Task.CompletedTask;
        }, Ct);
        await WaitUntilAsync(async () => await Admin.CountAsync(_kit.Db, "workspace.creation_requests") == 1); // the server applied it
        relay.ResetWithheldClients();
        host.Services.GetRequiredService<ControlPlaneDataSource>().DataSource.Clear(); // the relay reset every pooled control connection

        using (var lost = await running.WaitAsync(TimeSpan.FromSeconds(60), Ct))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode);
        }

        var outcomes = _kit.Session.Logs.Of(EventCapture.ControlOutcome).ToList();
        Assert.Contains(outcomes, static e => e.Fields["Outcome"] == "AmbiguousCommit"); // never classified as a rollback
        Assert.DoesNotContain(outcomes, static e => e.Fields["Outcome"] == "ServerRejectedCommit");
        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await _kit.RowsOfAsync(reserved)); // no phase B ran

        using (var busy = await CreateAsync(owner.Browser, key))
        {
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(busy));
        }

        await _kit.ExpireLeaseAsync(owner.UserId);
        using var taken = await CreateAsync(owner.Browser, key);
        Assert.Equal(reserved, await CreatedIdAsync(taken));
        await _kit.AssertOneLogicalCreationAsync(reserved, owner.UserId);
    }

    // ---------- TX-11: the client goes away ----------

    /// <summary>
    /// TX-11, before the phase B commit: the client aborts while phase B's settings insert is held. The cancellation reaches
    /// the database statement, phase B rolls back, nothing is created. The same request is not retried by the server; the
    /// client's own same-key retry gets 409 while the lease is live and creates the reserved id once after it expired.
    /// </summary>
    [Fact]
    public async Task TX11_a_client_abort_before_the_phase_B_commit_creates_nothing_and_the_same_key_retry_creates_once()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        await Admin.ExecAsync(_kit.Db, $"""
            CREATE FUNCTION workspace.test_gate_insert() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN PERFORM pg_advisory_lock({Gate}); PERFORM pg_advisory_unlock({Gate}); RETURN NEW; END $$;
            CREATE TRIGGER test_gate_insert BEFORE INSERT ON workspace.settings FOR EACH ROW EXECUTE FUNCTION workspace.test_gate_insert();
            """);
        await using var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", Gate);
        using var abort = new CancellationTokenSource();
        var sending = CreateAsync(owner.Browser, key, cancellation: abort.Token);
        await _kit.WaitForLockWaitersAsync("advisory", 1, "docrelay_app"); // phase B is running, before its COMMIT

        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        await WaitUntilAsync(async () => await _kit.LockWaitersAsync("advisory", "docrelay_app") == 0); // the statement was cancelled
        await AdvisoryAsync(admin, "pg_advisory_unlock", Gate);

        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await _kit.RowsOfAsync(reserved));
        Assert.Equal("pending", await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));

        await Admin.ExecAsync(_kit.Db, "DROP TRIGGER test_gate_insert ON workspace.settings");
        using (var busy = await CreateAsync(owner.Browser, key))
        {
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(busy));
        }

        await _kit.ExpireLeaseAsync(owner.UserId);
        using var retried = await CreateAsync(owner.Browser, key);
        Assert.Equal(reserved, await CreatedIdAsync(retried));
        await _kit.AssertOneLogicalCreationAsync(reserved, owner.UserId);
    }

    /// <summary>
    /// TX-11, after the phase B commit: the client aborts while phase B's COMMIT is held; the commit is never abandoned, so
    /// the workspace exists although the client saw no response. The same-key retry replays the one workspace.
    /// </summary>
    [Fact]
    public async Task TX11_a_lost_response_after_the_phase_B_commit_is_replayed_by_the_same_key_retry_without_duplicates()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        await InstallCommitGateAsync("workspace.settings");
        await using var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", Gate);
        using var abort = new CancellationTokenSource();
        var sending = CreateAsync(owner.Browser, key, cancellation: abort.Token);
        await _kit.WaitForLockWaitersAsync("advisory", 1, "docrelay_app"); // inside the phase B COMMIT

        // The client gives up while the COMMIT is held. The executor never abandons a COMMIT on cancellation, so the server-side
        // request keeps waiting (the in-memory test server completes the client's task only when the server side ends).
        await abort.CancelAsync();
        await Task.Delay(250, Ct);
        Assert.Equal(1L, await _kit.LockWaitersAsync("advisory", "docrelay_app")); // still inside the same COMMIT
        await AdvisoryAsync(admin, "pg_advisory_unlock", Gate);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending); // the client never sees the 201
        await WaitUntilAsync(async () => await Admin.CountAsync(_kit.Db, "workspace.workspaces") == 1); // the commit completed
        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);
        await WaitUntilAsync(async () => await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId) == "completed");

        using var retried = await CreateAsync(owner.Browser, key);
        Assert.Equal(reserved, await CreatedIdAsync(retried));
        await _kit.AssertOneLogicalCreationAsync(reserved, owner.UserId);
    }

    // ---------- TX-13: connection hygiene after failures ----------

    /// <summary>
    /// TX-13: with pools of ONE connection per role, a failed phase B (runtime, a statement error) and a rejected phase A
    /// commit (control) leave each single physical connection idle, outside any transaction, with no advisory lock and no
    /// user or workspace setting; the next requests on the very same backends are correctly authorized and isolated.
    /// </summary>
    [Fact]
    public async Task TX13_after_W01_failures_the_reused_connections_carry_no_scope_user_lock_or_aborted_transaction()
    {
        var host = await _kit.StartAsync(afterComposition: static s => s.Replace(ServiceDescriptor.Singleton(new HostDatabaseLimits(runtimePoolSize: 1, controlPoolSize: 1))));
        var a = await _kit.SignedInUserAsync(host);
        var b = await _kit.SignedInUserAsync(host);
        await InstallReservationCommitHookAsync();
        await Admin.ExecAsync(_kit.Db, """
            CREATE FUNCTION workspace.test_fail_settings() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE TRIGGER test_fail_settings BEFORE INSERT ON workspace.settings FOR EACH ROW EXECUTE FUNCTION workspace.test_fail_settings();
            """);

        var phaseBKey = NewKey();
        using (var failed = await CreateAsync(a.Browser, phaseBKey))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        var first = await BackendsAsync();
        await AssertCleanAsync(host, first);

        using (var failed = await CreateAsync(a.Browser, "w01-commit-fail-" + Guid.NewGuid().ToString("N")))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        await AssertCleanAsync(host, first);
        var aReserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", a.UserId);

        // The next requests on the same two backends: B creates and sees only its own; A sees none; neither reaches the other.
        await Admin.ExecAsync(_kit.Db, "DROP TRIGGER test_fail_settings ON workspace.settings");
        using (var created = await CreateAsync(b.Browser, NewKey()))
        {
            var bWorkspace = await CreatedIdAsync(created);
            Assert.Equal([bWorkspace], await DirectoryAsync(b));
            Assert.Empty(await DirectoryAsync(a));
            using var foreign = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{bWorkspace}", null);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        using (var notYet = await b.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{aReserved}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, notYet.StatusCode);
        }

        await _kit.ExpireLeaseAsync(a.UserId);
        using (var retried = await CreateAsync(a.Browser, phaseBKey))
        {
            Assert.Equal(aReserved, await CreatedIdAsync(retried));
        }

        Assert.Equal([aReserved], await DirectoryAsync(a));
        using (var other = await b.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{aReserved}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        }

        await AssertCleanAsync(host, first);
    }

    // ---------- helpers ----------

    private async Task InstallCommitGateAsync(string table) => await Admin.ExecAsync(_kit.Db, $"""
        CREATE FUNCTION workspace.test_gate_commit() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
        BEGIN PERFORM pg_advisory_lock({Gate}); PERFORM pg_advisory_unlock({Gate}); RETURN NULL; END $$;
        CREATE CONSTRAINT TRIGGER test_gate_commit AFTER INSERT ON {table}
          DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION workspace.test_gate_commit();
        """);

    /// <summary>Inside phase A's COMMIT: waits on the gate for <c>w01-commit-wait*</c> keys, raises for <c>w01-commit-fail*</c> keys.</summary>
    private async Task InstallReservationCommitHookAsync() => await Admin.ExecAsync(_kit.Db, $"""
        CREATE FUNCTION workspace.test_reservation_commit() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
        BEGIN
          IF NEW.idempotency_key LIKE 'w01-commit-wait%' THEN
            PERFORM pg_advisory_lock({Gate}::bigint);
            PERFORM pg_advisory_unlock({Gate}::bigint);
          ELSIF NEW.idempotency_key LIKE 'w01-commit-fail%' THEN
            RAISE EXCEPTION 'synthetic phase A commit failure';
          END IF;
          RETURN NULL;
        END $$;
        CREATE CONSTRAINT TRIGGER test_reservation_commit AFTER INSERT ON workspace.creation_requests
          DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION workspace.test_reservation_commit();
        """);

    private static async Task<(HttpStatusCode Status, TimeSpan Elapsed)> SessionCheckAsync(SignedInUser user)
    {
        var clock = Stopwatch.StartNew();
        using var response = await user.Browser.SendAsync(HttpMethod.Get, "/auth/session", null);
        return (response.StatusCode, clock.Elapsed);
    }

    private static async Task<List<Guid>> DirectoryAsync(SignedInUser user)
    {
        using var response = await user.Browser.SendAsync(HttpMethod.Get, "/workspaces", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await JsonAsync(response)).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetGuid())];
    }

    /// <summary>The single backend of each runtime role this database has (pools of one).</summary>
    private async Task<Dictionary<string, int>> BackendsAsync()
    {
        var rows = await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT usename || '|' || pid FROM pg_stat_activity
            WHERE datname = current_database() AND usename IN ('docrelay_app', 'docrelay_control') ORDER BY usename
            """);
        Assert.Equal(["docrelay_app", "docrelay_control"], rows.Select(static r => r.Split('|')[0]));
        return rows.ToDictionary(static r => r.Split('|')[0], static r => int.Parse(r.Split('|')[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Server view (the administrator): the same two backends, idle outside a transaction, holding no advisory lock. Client view
    /// (the host's own pools of one, so the very same physical connections): no user or workspace setting, no lock, and a
    /// statement succeeds (no aborted transaction).
    /// </summary>
    private async Task AssertCleanAsync(Api.TestApiHost host, Dictionary<string, int> expected)
    {
        Assert.Equal(expected, await BackendsAsync());
        Assert.Equal(["idle|0|", "idle|0|"], await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT a.state || '|' || (SELECT count(*) FROM pg_locks l WHERE l.pid = a.pid AND l.locktype = 'advisory') || '|' || coalesce(a.backend_xid::text, '')
            FROM pg_stat_activity a WHERE a.datname = current_database() AND a.usename IN ('docrelay_app', 'docrelay_control') ORDER BY a.usename
            """));
        await AssertConnectionCleanAsync(host.Services.GetRequiredService<ControlPlaneDataSource>().DataSource, expected["docrelay_control"]);
        await AssertConnectionCleanAsync(host.Services.GetRequiredService<RuntimeDataSource>().DataSource, expected["docrelay_app"]);
    }

    private static async Task AssertConnectionCleanAsync(NpgsqlDataSource source, int pid)
    {
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var probe = new NpgsqlCommand("""
            SELECT pg_backend_pid(), coalesce(current_setting('app.user_id', true), ''), coalesce(current_setting('app.workspace_id', true), ''),
                   (SELECT count(*) FROM pg_locks WHERE pid = pg_backend_pid() AND locktype = 'advisory')
            """, connection);
        await using var reader = await probe.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(pid, reader.GetInt32(0)); // the same physical connection, reused
        Assert.Equal("", reader.GetString(1));
        Assert.Equal("", reader.GetString(2));
        Assert.Equal(0L, reader.GetInt64(3));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail("the condition never became true");
    }

    private static IEnumerable<Exception> Chain(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
