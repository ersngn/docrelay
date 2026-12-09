using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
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
    private const int BootstrapLockNamespace = 0x57303142;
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
        await using var admin = await OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", BootstrapLockNamespace, UserLockKey(owner.UserId)); // the user's bootstrap lock

        var creating = CreateAsync(owner.Browser, NewKey());
        await WaitForLockWaitersAsync("advisory", 1);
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

        var admin = await OpenAdminAsync();
        await AdvisoryAsync(admin, "pg_advisory_lock", Gate);
        var first = CreateAsync(owner.Browser, key);
        await WaitForLockWaitersAsync("advisory", 1); // the first attempt is blocked inside its COMMIT, registry row written
        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);

        await _kit.ExpireLeaseAsync(owner.UserId); // its lease runs out while the commit is still in flight
        var takeover = CreateAsync(owner.Browser, key);
        await WaitForLockWaitersAsync("transactionid", 1); // the takeover's registry insert waits on the uncommitted key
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
            TransactionOutcome.Commit(await store.CompleteAsync(reservation, user, token, ct)), Ct);
    }

    private async Task<NpgsqlConnection> OpenAdminAsync()
    {
        var connection = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task AdvisoryAsync(NpgsqlConnection connection, string function, params int[] keys)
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

    private async Task WaitForLockWaitersAsync(string lockType, int count)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            if (await Admin.ScalarAsync<long>(_kit.Db, """
                    SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                    WHERE NOT l.granted AND l.locktype = $1 AND a.datname = current_database()
                    """, lockType) >= count)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"no session ever waited on a {lockType} lock");
    }

    /// <summary>The bootstrap's per-user lock key (CreationReservationStore.UserLockKey): SHA-256 of the big-endian id, first 4 bytes.</summary>
    private static int UserLockKey(Guid userId)
    {
        Span<byte> id = stackalloc byte[16];
        userId.TryWriteBytes(id, bigEndian: true, out _);
        return BinaryPrimitives.ReadInt32BigEndian(SHA256.HashData(id));
    }
}
