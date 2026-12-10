using System.Net;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Application;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// The W01 bootstrap under real interleavings on PostgreSQL 17.8 (design §12.2: B1, B2, B3, TX-08, TX-12; ADR-015 A9.3). Every
/// interleaving is synchronized deterministically: an administrator session holds an advisory lock that a test-only trigger
/// (or the per-user bootstrap lock itself) waits on, and progress is observed in <c>pg_locks</c>; nothing relies on timing.
/// </summary>
public sealed class WorkspaceBootstrapConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int Gate = 770_001;
        private WorkspaceTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceBootstrapConcurrencyTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    /// <summary>B1: the lease and expiry are computed from the database clock read after the lock waits, not the transaction start.</summary>
    [Fact]
    public async Task B1_reservation_times_are_taken_after_the_lock_wait()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        await using var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", BootstrapLockNamespace, UserLockKey(owner.UserId)); // the user's bootstrap lock

        var creating = CreateAsync(owner.Browser, NewKey());
        await _kit.WaitForLockWaitersAsync("advisory", 1);
        await Task.Delay(1_500, Ct); // the measured wait
        await AdvisoryAsync(admin, "pg_advisory_unlock", BootstrapLockNamespace, UserLockKey(owner.UserId));
        using var created = await creating;
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // created_at is the transaction start (before the wait); expires_at = clock after the locks + 24 h.
        var gap = await Admin.ScalarAsync<double>(_kit.Db,
            "SELECT extract(epoch FROM expires_at - created_at)::float8 FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);
        Assert.True(gap >= 24 * 3600 + 1.4, $"expires_at - created_at = {gap} s");
    }

    /// <summary>
    /// B2: an attempt whose lease expired while its phase B commit was still in flight wins the registry primary key; the
    /// takeover waits on the uncommitted row, then gets 23505 and answers 409; one workspace; the next same-key retry replays.
    /// </summary>
    [Fact]
    public async Task B2_the_registry_key_arbitrates_an_in_flight_holder_and_a_takeover_old_holder_commits()
    {
        var (host, owner, key, reserved, first, takeover) = await RaceAsync(failFirstCommit: false);

        using (var r1 = await first)
        {
            Assert.Equal(reserved, await CreatedIdAsync(r1)); // its commit was verified: 201 although its lease was lost
        }

        using (var r2 = await takeover)
        {
            Assert.Equal(HttpStatusCode.Conflict, r2.StatusCode);
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(r2));
            Assert.NotNull(r2.Headers.RetryAfter);
        }

        Assert.Equal((1L, 1L, 1L, 2L, 2L), await _kit.RowsOfAsync(reserved));
        using var replay = await CreateAsync(owner.Browser, key);
        Assert.Equal(reserved, await CreatedIdAsync(replay));
        Assert.Equal("completed", await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
        _ = host;
    }

    /// <summary>B3: when the in-flight holder's commit fails instead, the takeover's insert proceeds and creates the workspace with the same id.</summary>
    [Fact]
    public async Task B3_the_registry_key_arbitrates_an_in_flight_holder_and_a_takeover_old_holder_fails()
    {
        var (_, owner, _, reserved, first, takeover) = await RaceAsync(failFirstCommit: true);

        using (var r1 = await first)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, r1.StatusCode); // never 201 for a refused commit
        }

        using (var r2 = await takeover)
        {
            Assert.Equal(reserved, await CreatedIdAsync(r2));
        }

        Assert.Equal((1L, 1L, 1L, 2L, 2L), await _kit.RowsOfAsync(reserved));
        Assert.Equal(1L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.memberships WHERE user_id = $1", owner.UserId));
    }

    /// <summary>TX-08: phase C with a stale lease token changes nothing; only the current token completes the reservation.</summary>
    [Fact]
    public async Task TX08_a_stale_lease_token_never_completes_a_reservation()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        await WorkspaceFixtures.SeedReservationAsync(_kit.Db, owner.UserId, key, Guid.CreateVersion7(), "pending");
        var (id, current) = (await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM workspace.creation_requests WHERE idempotency_key = $1", key),
            await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT lease_token FROM workspace.creation_requests WHERE idempotency_key = $1", key));

        Assert.False(await CompleteAsync(host, owner.UserId, id, Guid.NewGuid())); // an older holder's token
        Assert.Equal($"pending|{current}", await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT status || '|' || lease_token FROM workspace.creation_requests WHERE id = $1", id)); // the new lease is intact
        Assert.True(await CompleteAsync(host, owner.UserId, id, current));
        Assert.Equal("completed|201|", await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT status || '|' || status_code || '|' || coalesce(lease_token::text, '') FROM workspace.creation_requests WHERE id = $1", id));
        Assert.False(await CompleteAsync(host, owner.UserId, id, current)); // and never twice
    }

    /// <summary>TX-12: a replay needs no in-memory state: another API instance (a restart) answers the same 201 from the database.</summary>
    [Fact]
    public async Task TX12_a_replay_on_another_api_instance_returns_the_same_workspace()
    {
        var first = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(first);
        var key = NewKey();
        using var created = await CreateAsync(owner.Browser, key);
        var id = await CreatedIdAsync(created);

        var restarted = await _kit.StartAsync(generateKeys: false);
        using var replay = await CreateAsync(owner.Browser.On(restarted), key);
        Assert.Equal(id, await CreatedIdAsync(replay));
        Assert.Equal((1L, 1L, 1L, 2L, 2L), await _kit.RowsOfAsync(id));
    }

    /// <summary>
    /// The completion time of phase C is the database clock after its row lock, not its transaction start: phase C waits on a
    /// row lock held by another session, and <c>completed_at</c> is not earlier than the moment that lock was released.
    /// </summary>
    [Fact]
    public async Task Phase_C_completed_at_is_the_completion_time_after_its_row_lock_wait()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        await Admin.ExecAsync(_kit.Db, $"""
            CREATE FUNCTION workspace.test_gate_commit() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN PERFORM pg_advisory_lock({Gate}); PERFORM pg_advisory_unlock({Gate}); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER test_gate_commit AFTER INSERT ON workspace.settings
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION workspace.test_gate_commit();
            """);
        await using var gate = await _kit.OpenAdminAsync();
        await using var rowLock = await _kit.OpenAdminAsync();
        await AdvisoryAsync(gate, "pg_advisory_lock", Gate);
        var creating = CreateAsync(owner.Browser, NewKey());
        await _kit.WaitForLockWaitersAsync("advisory", 1); // phase B is inside its COMMIT; phase A has committed

        await using var hold = await rowLock.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM workspace.creation_requests WHERE user_id = $1 FOR UPDATE", rowLock, hold))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = owner.UserId });
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        await AdvisoryAsync(gate, "pg_advisory_unlock", Gate); // phase B commits; phase C starts and waits on the row lock
        await _kit.WaitForLockWaitersAsync("transactionid", 1, "docrelay_control");
        await Task.Delay(1_500, Ct); // the measured wait
        var released = await ClockAsync(rowLock);
        await hold.CommitAsync(Ct);

        using var created = await creating;
        var id = await CreatedIdAsync(created);
        var (status, completedAt) = await CompletionAsync(owner.UserId);
        Assert.Equal("completed", status);
        Assert.True(completedAt >= released, $"completed_at {completedAt:O} is before the row lock was released at {released:O}");
        await _kit.AssertOneLogicalCreationAsync(id, owner.UserId);
    }

    /// <summary>The phase A repair writes the database clock read after the advisory and row locks, not its transaction start.</summary>
    [Fact]
    public async Task Phase_A_repair_completed_at_is_the_repair_time_after_its_lock_wait()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        using (var created = await CreateAsync(owner.Browser, key))
        {
            await CreatedIdAsync(created);
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.creation_requests SET status = 'pending', status_code = NULL, completed_at = NULL, lease_token = gen_random_uuid(), lease_until = now() + interval '1 minute' WHERE user_id = $1", owner.UserId);
        await using var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", BootstrapLockNamespace, UserLockKey(owner.UserId));
        var repairing = CreateAsync(owner.Browser, key);
        await _kit.WaitForLockWaitersAsync("advisory", 1, "docrelay_control");
        await Task.Delay(1_500, Ct);
        var released = await ClockAsync(admin);
        await AdvisoryAsync(admin, "pg_advisory_unlock", BootstrapLockNamespace, UserLockKey(owner.UserId));

        using var replay = await repairing;
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        var (status, completedAt) = await CompletionAsync(owner.UserId);
        Assert.Equal("completed", status);
        Assert.True(completedAt >= released, $"completed_at {completedAt:O} is before the lock was released at {released:O}");
    }

    private async Task<(string Status, DateTimeOffset CompletedAt)> CompletionAsync(Guid user)
    {
        var status = await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", user);
        return (status, await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, "SELECT completed_at FROM workspace.creation_requests WHERE user_id = $1", user));
    }

    // ---------- helpers ----------

    private async Task<(Api.TestApiHost Host, SignedInUser Owner, string Key, Guid Reserved, Task<HttpResponseMessage> First, Task<HttpResponseMessage> Takeover)> RaceAsync(bool failFirstCommit)
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        // Test-only, administrator-owned: every phase B commit waits on the gate; the first one fails when asked to.
        await Admin.ExecAsync(_kit.Db, $"""
            CREATE SEQUENCE workspace.test_commit_order;
            CREATE FUNCTION workspace.test_gate_commit() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN
              PERFORM pg_advisory_lock({Gate});
              PERFORM pg_advisory_unlock({Gate});
              IF {(failFirstCommit ? "true" : "false")} AND nextval('workspace.test_commit_order') = 1 THEN RAISE EXCEPTION 'synthetic failure'; END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER test_gate_commit AFTER INSERT ON workspace.settings
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION workspace.test_gate_commit();
            """);

        var admin = await _kit.OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", Gate);
        var first = CreateAsync(owner.Browser, key);
        await _kit.WaitForLockWaitersAsync("advisory", 1); // the first attempt is blocked inside its COMMIT, registry row written
        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);

        await _kit.ExpireLeaseAsync(owner.UserId); // its lease runs out while the commit is still in flight
        var takeover = CreateAsync(owner.Browser, key);
        await _kit.WaitForLockWaitersAsync("transactionid", 1); // the takeover's registry insert waits on the uncommitted key
        await AdvisoryAsync(admin, "pg_advisory_unlock", Gate);
        await admin.DisposeAsync();
        return (host, owner, key, reserved, first, takeover);
    }

    private static async Task<bool> CompleteAsync(Api.TestApiHost host, Guid user, Guid reservation, Guid token)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var store = scope.ServiceProvider.GetRequiredService<ICreationReservationStore>();
        return await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(user), async ct =>
            TransactionOutcome.Commit(await store.CompleteAsync(reservation, user, token, await store.NowAsync(ct), ct)), Ct);
    }
}
