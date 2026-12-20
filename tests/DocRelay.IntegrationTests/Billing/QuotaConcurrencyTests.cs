using DocRelay.Billing.Contracts;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// B01-T03 concurrency matrix of the quota port (design §5.6, §5.7, §9.1; criteria 3 and 4; invariants I-B4, I-B5, I-B6, I-B10)
/// on real PostgreSQL 17.8 with the runtime roles: QR-3, QR-6, QR-10, LK-1, LK-3, LK-4 and AT10-B, with QR-7 (ledger = counters)
/// after every scenario. Each command is the production port in its own tenant unit of work, so on its own pooled session.
/// The barriers are deterministic: a command holds its locks in its <c>beforeCommit</c> step until the other commands are
/// seen waiting on a lock (<c>pg_stat_activity</c>), never a sleep. Synthetic data only.
/// </summary>
public sealed class QuotaConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long Storage = 25_000_000_000L; // Professional revision 1
    private static readonly Guid Resource = Guid.CreateVersion7();
    private BillingTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await BillingTestKit.CreateAsync(fixture, nameof(QuotaConcurrencyTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> ProvisionedAsync()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        return workspace;
    }

    private static UsageReservationRequest Request(QuotaDimension dimension, string key, long quantity = 1, UsageAdmission admission = UsageAdmission.NewStart) =>
        new(dimension, admission, Resource, key, quantity);

    private Task<UsageReservationOutcome> ReserveAsync(Guid workspace, QuotaDimension dimension, string key, long quantity = 1,
        UsageAdmission admission = UsageAdmission.NewStart, Func<Task>? beforeCommit = null) =>
        _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => port.ReserveAsync(Request(dimension, key, quantity, admission), ct), beforeCommit: beforeCommit);

    private Task<bool> CommitAsync(Guid workspace, string key, Func<Task>? beforeCommit = null) =>
        _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => port.CommitAsync(key, ct), beforeCommit: beforeCommit);

    private Task<bool> ReleaseAsync(Guid workspace, string key, Func<Task>? beforeCommit = null) =>
        _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => port.ReleaseAsync(key, ct), beforeCommit: beforeCommit);

    private Task<string> CountersAsync(Guid workspace, string dimension) => BillingFixtures.CountersAsync(_kit.Db, workspace, dimension);

    private Task<string> StatusAsync(Guid workspace, string key) => Admin.ScalarAsync<string>(_kit.Db,
        "SELECT status FROM billing.usage_reservations WHERE workspace_id = $1 AND idempotency_key = $2", workspace, key);

    private Task<List<string>> LedgerKeysAsync(Guid workspace, string key) => Admin.ColumnAsync<string>(_kit.Db, """
        SELECT l.operation_key FROM billing.usage_ledger l JOIN billing.usage_reservations r ON r.id = l.reservation_id
        WHERE l.workspace_id = $1 AND r.idempotency_key = $2 ORDER BY l.created_at, l.operation_key COLLATE "C"
        """, workspace, key);

    /// <summary>
    /// The port's own refusal of a commit after a release: exactly its InvalidOperationException, with no database error
    /// inside (a deadlock or any other failure surfaced through the unit of work would not pass).
    /// </summary>
    private static void AssertCommitRefused(Exception? error)
    {
        var refused = Assert.IsType<InvalidOperationException>(error);
        Assert.Equal("A released or expired reservation cannot be committed.", refused.Message);
        Assert.Null(refused.InnerException);
    }

    private static bool IsDeadlock(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// QR-3 (criterion 3, I-B4; API-07, DB-05): 16 commands race for the last seat. They all wait on the account lock of a
    /// command that takes the second-to-last seat; when it commits, exactly one of them gets the last seat and 15 are Exceeded.
    /// No over-admission and no deadlock.
    /// </summary>
    [Fact]
    public async Task QR_3_sixteen_concurrent_reserves_for_the_last_seat_admit_exactly_one()
    {
        // 17 sessions at once (the holder and 16 racers) within the API runtime pool of 20 (HostDatabaseLimits.Api).
        var workspace = await ProvisionedAsync(); // seats 1/0 of 3 (the owner)
        Task<UsageReservationOutcome>[] racers = [];
        var holder = await ReserveAsync(workspace, QuotaDimension.Seats, "second-to-last", beforeCommit: async () =>
        {
            racers = [.. Enumerable.Range(0, 16).Select(i => Task.Run(() => ReserveAsync(workspace, QuotaDimension.Seats, $"racer-{i}"), Ct))];
            await _kit.WaitForLockWaitAsync(16);
        });
        Assert.Equal(ReservationResult.Reserved, holder.Result);

        var outcomes = await Task.WhenAll(racers);
        Assert.Single(outcomes, static o => o.Result == ReservationResult.Reserved);
        Assert.Equal(15, outcomes.Count(static o => o is { Result: ReservationResult.Exceeded, ReservationId: null }));
        Assert.Equal("1/2", await CountersAsync(workspace, "seats")); // committed + reserved = the limit
        Assert.Equal(2L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM billing.usage_reservations WHERE workspace_id = $1", workspace));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    /// <summary>
    /// QR-6 (I-B5): a commit and a release of one reservation race, in both orders. Commit first: both apply, the reservation
    /// ends released and the counters are back to zero. Release first: the commit is refused (a released reservation cannot be
    /// committed) and changes nothing. The status is re-read under the locks, so nothing is ever applied twice.
    /// </summary>
    [Fact]
    public async Task QR_6_a_racing_commit_and_release_are_applied_in_lock_order_and_never_twice()
    {
        var workspace = await ProvisionedAsync();

        // Commit first, release waiting.
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "commit-first")).Result);
        Task<bool>? release = null;
        Assert.True(await CommitAsync(workspace, "commit-first", async () =>
        {
            release = Task.Run(() => ReleaseAsync(workspace, "commit-first"), Ct);
            await _kit.WaitForLockWaitAsync();
        }));
        Assert.True(await release!);
        Assert.Equal("released", await StatusAsync(workspace, "commit-first"));
        Assert.Equal(["r:commit-first", "c:commit-first", "x:commit-first"], await LedgerKeysAsync(workspace, "commit-first"));
        Assert.Equal("0/0", await CountersAsync(workspace, "active_collections"));

        // Release first, commit waiting.
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "release-first")).Result);
        Task<bool>? commit = null;
        Assert.True(await ReleaseAsync(workspace, "release-first", async () =>
        {
            commit = Task.Run(() => CommitAsync(workspace, "release-first"), Ct);
            await _kit.WaitForLockWaitAsync();
        }));
        AssertCommitRefused(await Record.ExceptionAsync(() => commit!));
        Assert.Equal("released", await StatusAsync(workspace, "release-first"));
        Assert.Equal(["r:release-first", "x:release-first"], await LedgerKeysAsync(workspace, "release-first"));
        Assert.Equal("0/0", await CountersAsync(workspace, "active_collections"));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    /// <summary>
    /// QR-10 (I-B4, I-B5): one command reserves the last seat under key K and holds the account; a second command with the same
    /// request waits on the account and, once the first commits, answers AlreadyApplied with the same reservation: the key is
    /// looked up under the lock, so it is never Exceeded, a unique violation or a second effect.
    /// </summary>
    [Fact]
    public async Task QR_10_the_same_key_from_another_session_waits_and_is_AlreadyApplied()
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "earlier")).Result); // 1/1 of 3
        Task<UsageReservationOutcome>? second = null;
        var first = await ReserveAsync(workspace, QuotaDimension.Seats, "K", beforeCommit: async () =>
        {
            second = Task.Run(() => ReserveAsync(workspace, QuotaDimension.Seats, "K"), Ct);
            await _kit.WaitForLockWaitAsync();
        });
        var repeat = await second!;
        Assert.Equal(ReservationResult.Reserved, first.Result);
        Assert.Equal((ReservationResult.AlreadyApplied, first.ReservationId), (repeat.Result, repeat.ReservationId));
        Assert.Equal("1/2", await CountersAsync(workspace, "seats"));
        Assert.Equal(["r:K"], await LedgerKeysAsync(workspace, "K"));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    /// <summary>
    /// LK-1 (I-B10, design §5.7): commands that follow the one lock order never deadlock. (a) Gated commands: each checks its
    /// entitlement (<c>FOR SHARE</c>) and then reserves; the second waits only on the account. (b) Two multi-dimension reserves
    /// (seats, then storage). (c) A two-dimension commit command and a two-dimension release command. In each, the second
    /// command waits for the first and then completes.
    /// </summary>
    [Fact]
    public async Task LK_1_commands_in_the_lock_order_wait_for_each_other_and_never_deadlock()
    {
        var workspace = await ProvisionedAsync();

        // (a) The entitlement share lock, then the account.
        Task<(EntitlementDecision, ReservationResult)>? gatedSecond = null;
        Task<(EntitlementDecision, ReservationResult)> Gated(string key, Func<Task>? beforeCommit) => _kit.InUnitOfWorkAsync(workspace, async (port, services, ct) =>
            (await services.GetRequiredService<IEntitlementQuery>().CheckAsync(EntitlementDimension.InviteMember, ct),
             (await port.ReserveAsync(Request(QuotaDimension.Seats, key), ct)).Result), beforeCommit: beforeCommit);
        var gatedFirst = await Gated("gated-1", async () =>
        {
            gatedSecond = Task.Run(() => Gated("gated-2", null), Ct);
            await _kit.WaitForLockWaitAsync();
        });
        Assert.Equal((EntitlementDecision.Granted, ReservationResult.Reserved), gatedFirst);
        Assert.Equal((EntitlementDecision.Granted, ReservationResult.Reserved), await gatedSecond!);
        Assert.Equal("1/2", await CountersAsync(workspace, "seats"));

        // (b) Two multi-dimension reserves, both seats then storage (seats are freed first).
        Assert.True(await ReleaseAsync(workspace, "gated-1"));
        Assert.True(await ReleaseAsync(workspace, "gated-2"));
        Task<(ReservationResult, ReservationResult)> Both(string key, Func<Task>? between) => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            var seat = await port.ReserveAsync(Request(QuotaDimension.Seats, key + "-seat"), ct);
            if (between is not null)
            {
                await between();
            }

            return (seat.Result, (await port.ReserveAsync(Request(QuotaDimension.StorageBytes, key + "-bytes", 1_000), ct)).Result);
        });
        Task<(ReservationResult, ReservationResult)>? bothSecond = null;
        var bothFirst = await Both("m1", async () =>
        {
            bothSecond = Task.Run(() => Both("m2", null), Ct);
            await _kit.WaitForLockWaitAsync(); // m2 waits on the seat account, holding nothing of storage
        });
        Assert.Equal((ReservationResult.Reserved, ReservationResult.Reserved), bothFirst);
        Assert.Equal((ReservationResult.Reserved, ReservationResult.Reserved), await bothSecond!);
        Assert.Equal(("1/2", "0/2000"), (await CountersAsync(workspace, "seats"), await CountersAsync(workspace, "storage_bytes")));

        // (c) A two-dimension commit command and a two-dimension release command, both seats then storage.
        Task<bool> Transition(string key, bool commit, Func<Task>? between) => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            var seat = commit ? await port.CommitAsync(key + "-seat", ct) : await port.ReleaseAsync(key + "-seat", ct);
            if (between is not null)
            {
                await between();
            }

            return seat && (commit ? await port.CommitAsync(key + "-bytes", ct) : await port.ReleaseAsync(key + "-bytes", ct));
        });
        Task<bool>? releaser = null;
        Assert.True(await Transition("m1", commit: true, async () =>
        {
            releaser = Task.Run(() => Transition("m2", commit: false, null), Ct);
            await _kit.WaitForLockWaitAsync();
        }));
        Assert.True(await releaser!);
        Assert.Equal(("2/0", "1000/0"), (await CountersAsync(workspace, "seats"), await CountersAsync(workspace, "storage_bytes")));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    /// <summary>
    /// LK-1 reversed-order control: a session that takes the storage account and then the seat account, against the port taking
    /// seats and then storage, deadlocks and PostgreSQL ends one of them with 40P01. This is the failure the one lock order (and
    /// LK-4) rules out; the port's command is the one that must follow it. Afterwards the counters and the ledger still agree.
    /// </summary>
    [Fact]
    public async Task LK_1_control_a_reversed_lock_order_against_the_port_deadlocks()
    {
        var workspace = await ProvisionedAsync();
        await using var reversed = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        await reversed.OpenAsync(Ct);
        await using var transaction = await reversed.BeginTransactionAsync(Ct);
        async Task LockAccountAsync(string dimension)
        {
            await using var command = new NpgsqlCommand(
                "SELECT id FROM billing.usage_accounts WHERE workspace_id = $1 AND dimension = $2 FOR NO KEY UPDATE", reversed, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = workspace });
            command.Parameters.Add(new NpgsqlParameter { Value = dimension });
            await command.ExecuteScalarAsync(Ct);
        }

        Task? reversedSeats = null;
        var port = _kit.InUnitOfWorkAsync(workspace, async (p, _, ct) =>
        {
            await p.ReserveAsync(Request(QuotaDimension.Seats, "in-order-seat"), ct);
            await LockAccountAsync("storage_bytes");      // the reversed session holds storage ...
            reversedSeats = LockAccountAsync("seats");    // ... and waits for the port's seat account
            await _kit.WaitForLockWaitAsync();
            return await p.ReserveAsync(Request(QuotaDimension.StorageBytes, "in-order-bytes", 5), ct); // closes the cycle
        });

        var portError = await Record.ExceptionAsync(() => port);
        var reversedError = await Record.ExceptionAsync(() => reversedSeats!);
        Assert.True(IsDeadlock(portError) ^ IsDeadlock(reversedError), "exactly one side is the deadlock victim (40P01)");
        await transaction.RollbackAsync(Ct);
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    /// <summary>
    /// LK-3 (I-B10, design §5.7): command A releases R and then reserves on the same account; command B commits R. Both
    /// interleavings, and A in the other step order (reserve, then release), end without 40P01 and with defined outcomes:
    /// whichever command holds the account first decides, and a commit after the release is refused.
    /// </summary>
    [Theory]
    [InlineData("release-then-reserve", true)]
    [InlineData("release-then-reserve", false)]
    [InlineData("reserve-then-release", true)]
    public async Task LK_3_release_and_reserve_racing_a_commit_of_the_same_reservation_never_deadlock(string order, bool aFirst)
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "R")).Result);
        Task<(bool Released, ReservationResult Reserved)> CommandA(Func<Task>? between) => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            if (order == "release-then-reserve")
            {
                var released = await port.ReleaseAsync("R", ct);
                if (between is not null)
                {
                    await between();
                }

                return (released, (await port.ReserveAsync(Request(QuotaDimension.ActiveCollections, "N"), ct)).Result);
            }

            var reserved = await port.ReserveAsync(Request(QuotaDimension.ActiveCollections, "N"), ct);
            if (between is not null)
            {
                await between();
            }

            return (await port.ReleaseAsync("R", ct), reserved.Result);
        });

        Exception? commitError;
        (bool Released, ReservationResult Reserved) a;
        if (aFirst)
        {
            Task<bool>? b = null;
            a = await CommandA(async () =>
            {
                b = Task.Run(() => CommitAsync(workspace, "R"), Ct);
                await _kit.WaitForLockWaitAsync(); // B waits on the account
            });
            commitError = await Record.ExceptionAsync(() => b!);
            AssertCommitRefused(commitError); // a released reservation cannot be committed; never a deadlock
            Assert.Equal(["r:R", "x:R"], await LedgerKeysAsync(workspace, "R"));
        }
        else
        {
            Task<(bool, ReservationResult)>? pending = null;
            Assert.True(await CommitAsync(workspace, "R", async () =>
            {
                pending = Task.Run(() => CommandA(null), Ct);
                await _kit.WaitForLockWaitAsync(); // A waits on the account
            }));
            a = await pending!;
            Assert.Equal(["r:R", "c:R", "x:R"], await LedgerKeysAsync(workspace, "R"));
        }

        Assert.Equal((true, ReservationResult.Reserved), a);
        Assert.Equal("released", await StatusAsync(workspace, "R"));
        Assert.Equal("0/1", await CountersAsync(workspace, "active_collections"));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    /// <summary>
    /// LK-4 (design §5.7, owner instruction: seats → active collections → storage): within one transaction the port refuses,
    /// before any lock, a dimension that comes before one it already locked: a reserve, a commit or a release. The same dimension
    /// again, and the order in a new transaction of the same scope, are allowed. The refused command rolls back completely.
    /// </summary>
    [Fact]
    public async Task LK_4_the_port_refuses_an_earlier_dimension_after_a_later_one_in_one_transaction()
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "seat")).Result);
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "collection")).Result);
        const string State = "SELECT (SELECT count(*) FROM billing.usage_ledger WHERE workspace_id = $1) || '|' || (SELECT sum(version) FROM billing.usage_accounts WHERE workspace_id = $1)";
        var before = await Admin.ScalarAsync<string>(_kit.Db, State, workspace);

        await AssertOutOfOrderAsync(() => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            await port.ReserveAsync(Request(QuotaDimension.StorageBytes, "late-bytes", 10), ct);
            return await port.ReserveAsync(Request(QuotaDimension.Seats, "early-seat"), ct);
        }));
        await AssertOutOfOrderAsync(() => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            await port.ReserveAsync(Request(QuotaDimension.StorageBytes, "late-bytes", 10), ct);
            return await port.CommitAsync("collection", ct);
        }));
        await AssertOutOfOrderAsync(() => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            await port.CommitAsync("collection", ct);
            return await port.ReleaseAsync("seat", ct);
        }));
        Assert.Equal(before, await Admin.ScalarAsync<string>(_kit.Db, State, workspace)); // all three rolled back

        // Refused before any lock (code review m-1): another session holds the seat account; the out-of-order call must not
        // wait for it, it is refused at once.
        await using (var holder = new NpgsqlConnection(_kit.Db.AdminConnectionString))
        {
            await holder.OpenAsync(Ct);
            await using var hold = await holder.BeginTransactionAsync(Ct);
            await using (var lockSeats = new NpgsqlCommand(
                "SELECT id FROM billing.usage_accounts WHERE workspace_id = $1 AND dimension = 'seats' FOR NO KEY UPDATE", holder, hold))
            {
                lockSeats.Parameters.Add(new NpgsqlParameter { Value = workspace });
                await lockSeats.ExecuteScalarAsync(Ct);
            }

            await AssertOutOfOrderAsync(() => _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
            {
                await port.ReserveAsync(Request(QuotaDimension.StorageBytes, "late-bytes", 10), ct);
                return await port.ReserveAsync(Request(QuotaDimension.Seats, "early-seat"), ct);
            }).WaitAsync(TimeSpan.FromSeconds(10), Ct)); // a guard after the lock waits for the holder: a timeout, not this refusal
            await hold.RollbackAsync(Ct);
        }

        // In order, the same dimension again, and a new transaction in the same scope.
        using var scope = _kit.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
        var port = scope.ServiceProvider.GetRequiredService<IUsageReservations>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        Assert.True(await unitOfWork.ExecuteAsync(async ct =>
        {
            var ok = await port.CommitAsync("seat", ct) && await port.CommitAsync("collection", ct)
                && (await port.ReserveAsync(Request(QuotaDimension.StorageBytes, "bytes-1", 10), ct)).Result == ReservationResult.Reserved
                && (await port.ReserveAsync(Request(QuotaDimension.StorageBytes, "bytes-2", 10), ct)).Result == ReservationResult.Reserved;
            return TransactionOutcome.Commit(ok);
        }, Ct));
        Assert.True(await unitOfWork.ExecuteAsync(async ct =>
            TransactionOutcome.Commit((await port.ReserveAsync(Request(QuotaDimension.Seats, "next-transaction"), ct)).Result == ReservationResult.Reserved), Ct));
        Assert.Equal(("2/1", "1/0", "0/20"),
            (await CountersAsync(workspace, "seats"), await CountersAsync(workspace, "active_collections"), await CountersAsync(workspace, "storage_bytes")));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }

    private static async Task AssertOutOfOrderAsync(Func<Task> command)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(command);
        Assert.Equal("Quota dimensions are locked in the order seats, active collections, storage within one transaction.", refused.Message);
        Assert.Null(refused.InnerException);
    }

    /// <summary>
    /// AT10-B (criterion 4, AT-10's B01 half; OD-B01-5): with storage full, a NewStart and an ExistingDelivery race on the
    /// account. Whatever the order, the NewStart is refused and the ExistingDelivery within the 10 % allowance is admitted; the
    /// allowance is bounded, and committing the delivery keeps the bound.
    /// </summary>
    [Fact]
    public async Task AT10_B_over_the_limit_a_new_start_is_refused_while_an_existing_delivery_continues()
    {
        var workspace = await ProvisionedAsync();
        Task<UsageReservationOutcome>[] racers = [];
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "fill", Storage, beforeCommit: async () =>
        {
            racers =
            [
                Task.Run(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "new-start", 1), Ct),
                Task.Run(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "delivery", Storage / 10, UsageAdmission.ExistingDelivery), Ct),
            ];
            await _kit.WaitForLockWaitAsync(2);
        })).Result);
        var outcomes = await Task.WhenAll(racers);
        Assert.Equal((ReservationResult.Exceeded, ReservationResult.Reserved), (outcomes[0].Result, outcomes[1].Result));
        Assert.True(await CommitAsync(workspace, "delivery"));
        Assert.Equal(ReservationResult.Exceeded, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "beyond", 1, UsageAdmission.ExistingDelivery)).Result);
        Assert.Equal($"{Storage / 10}/{Storage}", await CountersAsync(workspace, "storage_bytes"));
        await BillingFixtures.AssertLedgerMatchesCountersAsync(_kit.Db, workspace);
    }
}
