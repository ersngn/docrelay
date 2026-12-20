using System.Data.Common;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.Billing.Infrastructure.Quotas;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// B01-T02 quota reservations (design §5.6, §5.7; criteria 3 and 4; invariants I-B4..I-B6, I-B8, I-B10) on real PostgreSQL 17.8
/// with the runtime roles, through the production port in a tenant unit of work, on trials provisioned by the real consumer:
/// QR-1, QR-2, QR-4, QR-5, QR-7 (after every test), QR-9, QR-11, QR-12, QR-13, QR-14, TI-2 and LK-2. The concurrency matrix
/// (QR-3, QR-6, QR-10, LK-1, LK-3, AT10-B) is B01-T03. Synthetic data only.
/// </summary>
public sealed class QuotaReservationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long Storage = 25_000_000_000L; // Professional revision 1
    private BillingTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await BillingTestKit.CreateAsync(fixture, nameof(QuotaReservationTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private async Task<Guid> ProvisionedAsync()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        return workspace;
    }

    private Task<UsageReservationOutcome> ReserveAsync(Guid workspace, QuotaDimension dimension, string key, long quantity = 1,
        UsageAdmission admission = UsageAdmission.NewStart, Guid? resource = null) =>
        _kit.InUnitOfWorkAsync(workspace, (port, _, ct) =>
            port.ReserveAsync(new UsageReservationRequest(dimension, admission, resource ?? Resource, key, quantity), ct));

    private Task<bool> CommitAsync(Guid workspace, string key) => _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => port.CommitAsync(key, ct));

    private Task<bool> ReleaseAsync(Guid workspace, string key) => _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => port.ReleaseAsync(key, ct));

    private static readonly Guid Resource = Guid.CreateVersion7();

    private Task<string> CountersAsync(Guid workspace, string dimension) => Admin.ScalarAsync<string>(_kit.Db,
        "SELECT committed || '/' || reserved FROM billing.usage_accounts WHERE workspace_id = $1 AND dimension = $2", workspace, dimension);

    /// <summary>QR-7 (I-B6): for every account, the ledger sums equal the counters; every reservation key has its ledger rows.</summary>
    private async Task AssertLedgerMatchesCountersAsync(Guid workspace)
    {
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(*) FROM billing.usage_accounts a
            CROSS JOIN LATERAL (SELECT coalesce(sum(l.committed_delta), 0) AS c, coalesce(sum(l.reserved_delta), 0) AS r FROM billing.usage_ledger l
                                WHERE l.workspace_id = a.workspace_id AND l.usage_account_id = a.id) t
            WHERE a.workspace_id = $1 AND (a.committed <> t.c OR a.reserved <> t.r)
            """, workspace));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(*) FROM billing.usage_reservations r
            WHERE r.workspace_id = $1 AND NOT EXISTS (SELECT 1 FROM billing.usage_ledger l WHERE l.workspace_id = r.workspace_id
                AND l.reservation_id = r.id AND l.operation_key = 'r:' || r.idempotency_key)
            """, workspace));
    }

    /// <summary>QR-1 (criterion 3, I-B4): NewStart within, at and over the seat limit (3; the owner holds 1).</summary>
    [Fact]
    public async Task QR_1_NewStart_is_reserved_within_and_at_the_limit_and_Exceeded_over_it()
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "seat-1")).Result);
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "seat-2")).Result); // at the limit
        var over = await ReserveAsync(workspace, QuotaDimension.Seats, "seat-3");
        Assert.Equal((ReservationResult.Exceeded, (Guid?)null), (over.Result, over.ReservationId));
        Assert.Equal("1/2", await CountersAsync(workspace, "seats"));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM billing.usage_reservations WHERE workspace_id = $1 AND idempotency_key = 'seat-3'", workspace));

        // Committed usage counts against the bound as well.
        Assert.True(await CommitAsync(workspace, "seat-1"));
        Assert.Equal("2/1", await CountersAsync(workspace, "seats"));
        Assert.Equal(ReservationResult.Exceeded, (await ReserveAsync(workspace, QuotaDimension.Seats, "seat-4")).Result);
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>
    /// QR-2 (criterion 4, OD-B01-5): with storage full for NewStart, ExistingDelivery may use up to the limit × 1.10 and no more;
    /// ExistingDelivery on another dimension is refused; an entitlement with no allowance (0 basis points) bounds it at the limit.
    /// </summary>
    [Fact]
    public async Task QR_2_ExistingDelivery_uses_the_bounded_allowance_only_for_storage()
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "s-1", Storage)).Result);
        Assert.Equal(ReservationResult.Exceeded, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "s-2", 1)).Result); // NewStart: limit
        Assert.Equal(ReservationResult.Exceeded,
            (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "s-3", Storage / 10 + 1, UsageAdmission.ExistingDelivery)).Result);
        Assert.Equal(ReservationResult.Reserved,
            (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "s-4", Storage / 10, UsageAdmission.ExistingDelivery)).Result); // exactly ×1.10
        Assert.Equal(ReservationResult.Exceeded,
            (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "s-5", 1, UsageAdmission.ExistingDelivery)).Result);
        Assert.Equal($"0/{Storage + Storage / 10}", await CountersAsync(workspace, "storage_bytes"));

        await Assert.ThrowsAsync<ArgumentException>(() => ReserveAsync(workspace, QuotaDimension.Seats, "s-6", 1, UsageAdmission.ExistingDelivery));
        await Assert.ThrowsAsync<ArgumentException>(() => ReserveAsync(workspace, QuotaDimension.ActiveCollections, "s-7", 1, UsageAdmission.ExistingDelivery));

        var noAllowance = await ProvisionedAsync();
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.entitlements SET features = jsonb_set(features, '{storageOverageBasisPoints}', '0') WHERE workspace_id = $1", noAllowance);
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(noAllowance, QuotaDimension.StorageBytes, "n-1", Storage)).Result);
        Assert.Equal(ReservationResult.Exceeded, (await ReserveAsync(noAllowance, QuotaDimension.StorageBytes, "n-2", 1, UsageAdmission.ExistingDelivery)).Result);
        await AssertLedgerMatchesCountersAsync(workspace);
        await AssertLedgerMatchesCountersAsync(noAllowance);
    }

    /// <summary>QR-4 (I-B4): a released unit can be reserved again under a new key; counters never go negative.</summary>
    [Fact]
    public async Task QR_4_a_released_unit_is_reserved_again_under_a_new_key()
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "a")).Result);
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "b")).Result);
        Assert.True(await CommitAsync(workspace, "b"));
        Assert.True(await ReleaseAsync(workspace, "a")); // reserved → released
        Assert.True(await ReleaseAsync(workspace, "b")); // committed → released
        Assert.Equal("1/0", await CountersAsync(workspace, "seats"));
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "a-2")).Result);
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "b-2")).Result);
        Assert.Equal("1/2", await CountersAsync(workspace, "seats"));
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>QR-5 (I-B5): each operation key changes the counters at most once.</summary>
    [Fact]
    public async Task QR_5_repeated_reserve_commit_and_release_change_the_counters_once()
    {
        var workspace = await ProvisionedAsync();
        var first = await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "k");
        var again = await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "k");
        Assert.Equal((ReservationResult.Reserved, ReservationResult.AlreadyApplied), (first.Result, again.Result));
        Assert.Equal(first.ReservationId, again.ReservationId);
        Assert.Equal("0/1", await CountersAsync(workspace, "active_collections"));

        Assert.True(await CommitAsync(workspace, "k"));
        Assert.False(await CommitAsync(workspace, "k"));
        Assert.Equal(ReservationResult.AlreadyApplied, (await ReserveAsync(workspace, QuotaDimension.ActiveCollections, "k")).Result); // committed
        Assert.Equal("1/0", await CountersAsync(workspace, "active_collections"));

        Assert.True(await ReleaseAsync(workspace, "k"));
        Assert.False(await ReleaseAsync(workspace, "k"));
        Assert.Equal("0/0", await CountersAsync(workspace, "active_collections"));
        Assert.Equal(["c:k|1|-1", "r:k|0|1", "x:k|-1|0"], await Admin.ColumnAsync<string>(_kit.Db,
            "SELECT operation_key || '|' || committed_delta || '|' || reserved_delta FROM billing.usage_ledger WHERE workspace_id = $1 AND operation_key LIKE '_:k' ORDER BY operation_key COLLATE \"C\"",
            workspace));
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>QR-9 (truthful answers): a rollback after Reserved leaves no counter, reservation or ledger change.</summary>
    [Fact]
    public async Task QR_9_a_rolled_back_reservation_leaves_nothing()
    {
        var workspace = await ProvisionedAsync();
        var outcome = await _kit.InUnitOfWorkAsync(workspace, (port, _, ct) =>
            port.ReserveAsync(new UsageReservationRequest(QuotaDimension.StorageBytes, UsageAdmission.NewStart, Resource, "rb", 1000), ct), rollback: true);
        Assert.Equal(ReservationResult.Reserved, outcome.Result);
        Assert.Equal("0/0", await CountersAsync(workspace, "storage_bytes"));
        Assert.Equal((1L, 1L, 3L, 0L, 1L), await BillingFixtures.RowsAsync(_kit.Db, workspace));
    }

    /// <summary>
    /// QR-11 (I-B4): a key is never reused: after release, or with another resource, quantity, admission or dimension, the port
    /// throws (sequential) and changes nothing. A concurrent reuse on another dimension (another account lock) fails with 23505
    /// on the unique key and rolls back. An unknown key cannot be committed or released.
    /// </summary>
    [Fact]
    public async Task QR_11_a_key_is_never_reused_and_an_unknown_key_throws()
    {
        var workspace = await ProvisionedAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "s", 500)).Result);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "s", 500, resource: Guid.CreateVersion7()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "s", 501));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "s", 500, UsageAdmission.ExistingDelivery));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(workspace, QuotaDimension.ActiveCollections, "s"));
        Assert.True(await ReleaseAsync(workspace, "s"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "s", 500));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(workspace, "s")); // released
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(workspace, "never"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseAsync(workspace, "never"));
        Assert.Equal("0/0", await CountersAsync(workspace, "storage_bytes"));
        Assert.Equal("0/0", await CountersAsync(workspace, "active_collections"));

        // Concurrent reuse on another dimension: T1 holds storage key "c" uncommitted; T2 reserves "c" on active collections,
        // passes its key lookup (T1 is not visible) and waits on the unique key; T1 commits; T2 fails with 23505 and rolls back.
        Task<UsageReservationOutcome>? second = null;
        var first = await _kit.InUnitOfWorkAsync(workspace, (port, _, ct) =>
                port.ReserveAsync(new UsageReservationRequest(QuotaDimension.StorageBytes, UsageAdmission.NewStart, Resource, "c", 10), ct),
            beforeCommit: async () =>
            {
                second = ReserveAsync(workspace, QuotaDimension.ActiveCollections, "c");
                await _kit.WaitForLockWaitAsync();
            });
        Assert.Equal(ReservationResult.Reserved, first.Result);
        var loser = await Assert.ThrowsAnyAsync<Exception>(() => second!);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Postgres(loser)?.SqlState);
        Assert.Equal("0/0", await CountersAsync(workspace, "active_collections"));
        Assert.Equal("0/10", await CountersAsync(workspace, "storage_bytes"));
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>
    /// QR-12 (I-B6): a 176-character key works through reserve, commit and release (ledger keys stay within 180); caller keys
    /// that look like port prefixes (<c>c:x</c>, <c>p:seats</c>) never collide with the port's or provisioning's ledger keys; 177
    /// characters and characters outside the alphabet are refused.
    /// </summary>
    [Fact]
    public async Task QR_12_prefixed_ledger_keys_never_collide_and_the_key_shape_is_enforced()
    {
        var workspace = await ProvisionedAsync();
        var longest = new string('k', 176);
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, longest, 7)).Result);
        Assert.True(await CommitAsync(workspace, longest));
        Assert.True(await ReleaseAsync(workspace, longest));
        foreach (var key in new[] { "c:x", "p:seats" })
        {
            Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, key, 3)).Result);
            Assert.True(await CommitAsync(workspace, key));
        }

        Assert.Equal(["c:c:x", "c:p:seats", "p:seats", "r:c:x", "r:p:seats"], await Admin.ColumnAsync<string>(_kit.Db,
            "SELECT operation_key FROM billing.usage_ledger WHERE workspace_id = $1 AND length(operation_key) < 20 ORDER BY operation_key COLLATE \"C\"", workspace));
        foreach (var bad in new[] { new string('k', 177), "", "has space", "ünicode", "semi;colon", "k\n", new string('k', 176) + "\n", "k\r", "\nk" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, bad, 1));
        }

        Assert.Equal("6/0", await CountersAsync(workspace, "storage_bytes"));
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>QR-13 (I-B4): quantities outside 1..10¹⁵ and a seat quantity other than 1 are refused before any change.</summary>
    [Fact]
    public async Task QR_13_out_of_range_quantities_are_refused_and_change_nothing()
    {
        var workspace = await ProvisionedAsync();
        foreach (var (dimension, quantity) in new[]
                 {
                     (QuotaDimension.StorageBytes, 1_000_000_000_000_001L), (QuotaDimension.StorageBytes, 0L), (QuotaDimension.StorageBytes, -1L),
                     (QuotaDimension.Seats, 2L), (QuotaDimension.ActiveCollections, 2L),
                 })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => ReserveAsync(workspace, dimension, $"q{quantity}", quantity));
        }

        await Assert.ThrowsAnyAsync<ArgumentException>(() => ReserveAsync(workspace, (QuotaDimension)99, "undefined"));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "undefined-admission", 1, (UsageAdmission)99));
        Assert.Equal((1L, 1L, 3L, 0L, 1L), await BillingFixtures.RowsAsync(_kit.Db, workspace));
    }

    /// <summary>
    /// QR-15 (code review M-3): several port calls in one unit of work, as a multi-step command would make: reserve, the same key
    /// again (AlreadyApplied), commit, release, then a new key; the counters and the ledger stay exact. Exceeded and
    /// NotProvisioned write nothing at all (no ledger row, no counter version change); an expired reservation (D02's state) can be
    /// neither reserved again, committed nor released.
    /// </summary>
    [Fact]
    public async Task QR_15_several_calls_in_one_unit_of_work_and_refusals_that_write_nothing()
    {
        var workspace = await ProvisionedAsync();
        var outcomes = await _kit.InUnitOfWorkAsync(workspace, async (port, _, ct) =>
        {
            var request = new UsageReservationRequest(QuotaDimension.Seats, UsageAdmission.NewStart, Resource, "one", 1);
            var first = await port.ReserveAsync(request, ct);
            var again = await port.ReserveAsync(request, ct);
            var committed = await port.CommitAsync("one", ct);
            var released = await port.ReleaseAsync("one", ct);
            var next = await port.ReserveAsync(request with { OperationKey = "two" }, ct);
            return (first.Result, again.Result, first.ReservationId == again.ReservationId, committed, released, next.Result);
        });
        Assert.Equal((ReservationResult.Reserved, ReservationResult.AlreadyApplied, true, true, true, ReservationResult.Reserved), outcomes);
        Assert.Equal("1/1", await CountersAsync(workspace, "seats"));
        await AssertLedgerMatchesCountersAsync(workspace);

        // Refusals write nothing: fill the seats, then Exceeded; NotProvisioned in an unprovisioned workspace.
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.Seats, "three")).Result);
        const string State = "SELECT (SELECT count(*) FROM billing.usage_ledger WHERE workspace_id = $1) || '|' || (SELECT sum(version) FROM billing.usage_accounts WHERE workspace_id = $1)";
        var before = await Admin.ScalarAsync<string>(_kit.Db, State, workspace);
        Assert.Equal(ReservationResult.Exceeded, (await ReserveAsync(workspace, QuotaDimension.Seats, "four")).Result);
        Assert.Equal(before, await Admin.ScalarAsync<string>(_kit.Db, State, workspace));
        var (_, bare) = await _kit.WorkspaceAsync();
        Assert.Equal(ReservationResult.NotProvisioned, (await ReserveAsync(bare, QuotaDimension.StorageBytes, "nothing", 5)).Result);
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await BillingFixtures.RowsAsync(_kit.Db, bare));

        // An expired reservation (D02 sets the state; B01 has no expiry) is terminal for this port.
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "exp", 9)).Result);
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.usage_reservations SET status = 'expired' WHERE workspace_id = $1 AND idempotency_key = 'exp'", workspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "exp", 9));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(workspace, "exp"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseAsync(workspace, "exp"));
    }

    /// <summary>
    /// QR-16 (code review M-3): the bound is overflow-safe at the extreme. With a storage limit of <see cref="long.MaxValue"/> and
    /// the 10 % allowance, limit × basis points exceeds 64 bits; the port still reserves 10¹⁵ correctly.
    /// </summary>
    [Fact]
    public async Task QR_16_the_bound_is_exact_at_the_largest_limit()
    {
        var workspace = await ProvisionedAsync();
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.entitlements SET storage_limit_bytes = 9223372036854775807 WHERE workspace_id = $1", workspace);
        Assert.Equal(ReservationResult.Reserved,
            (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "big", UsageReservations.MaxQuantity, UsageAdmission.ExistingDelivery)).Result);
        Assert.Equal(ReservationResult.Reserved,
            (await ReserveAsync(workspace, QuotaDimension.StorageBytes, "big-2", UsageReservations.MaxQuantity)).Result);
        Assert.Equal($"0/{2 * UsageReservations.MaxQuantity}", await CountersAsync(workspace, "storage_bytes"));
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>
    /// QR-14 (I-B4, I-B6): the scope's context tracks the account (an unlocked read); another session commits a reservation; the
    /// port then reserves in the first context. Relative updates keep the counters and the ledger equal (no lost update).
    /// </summary>
    [Fact]
    public async Task QR_14_an_earlier_tracked_read_in_the_same_context_causes_no_lost_update()
    {
        var workspace = await ProvisionedAsync();
        await _kit.InUnitOfWorkAsync(workspace, async (port, services, ct) =>
        {
            var db = services.GetRequiredService<BillingDbContext>();
            var tracked = await db.ExecuteInTenantTransactionAsync(c => db.UsageAccounts.SingleAsync(a => a.Dimension == "storage_bytes", c), ct); // tracked, unlocked
            Assert.Equal(0L, tracked.Reserved);
            await Task.Run(() => ReserveAsync(workspace, QuotaDimension.StorageBytes, "other-session", 100), ct); // commits elsewhere
            return await port.ReserveAsync(new UsageReservationRequest(QuotaDimension.StorageBytes, UsageAdmission.NewStart, Resource, "this-session", 50), ct);
        });
        Assert.Equal("0/150", await CountersAsync(workspace, "storage_bytes"));
        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>
    /// TI-2 (I-B8): in workspace A's scope the port cannot see or change workspace B's rows: an unprovisioned A is NotProvisioned
    /// even though B is provisioned, and B's key is unknown in A's scope.
    /// </summary>
    [Fact]
    public async Task TI_2_the_port_never_sees_or_reserves_another_workspaces_rows()
    {
        var b = await ProvisionedAsync();
        var (_, a) = await _kit.WorkspaceAsync();
        Assert.Equal(ReservationResult.Reserved, (await ReserveAsync(b, QuotaDimension.Seats, "b-key")).Result);
        var outcome = await ReserveAsync(a, QuotaDimension.Seats, "a-key");
        Assert.Equal((ReservationResult.NotProvisioned, (Guid?)null), (outcome.Result, outcome.ReservationId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(a, "b-key"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseAsync(a, "b-key"));
        Assert.Equal("1/1", await CountersAsync(b, "seats"));
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await BillingFixtures.RowsAsync(_kit.Db, a));
    }

    /// <summary>
    /// LK-2 (I-B10, design §5.7): the generated SQL. The provider locks only the entitlement (<c>FOR SHARE OF e</c>); reserve
    /// takes exactly one lock, the account (<c>FOR NO KEY UPDATE</c>), and never locks an entitlement or a reservation; commit and
    /// release lock the account and then the reservation, nothing else; counters and statuses change by relative or conditional
    /// updates only (no tracked UPDATE of a counter).
    /// </summary>
    [Fact]
    public async Task LK_2_the_generated_sql_takes_the_declared_locks_in_order()
    {
        var recorder = new SqlRecorder();
        var host = await _kit.Workspaces.StartAsync(afterComposition: services =>
            services.ConfigureDbContext<BillingDbContext>((_, options) => options.AddInterceptors(recorder)), generateKeys: false);
        var workspace = await ProvisionedAsync();

        recorder.Clear();
        await _kit.InUnitOfWorkAsync(workspace, (_, services, ct) =>
            services.GetRequiredService<IEntitlementQuery>().CheckAsync(EntitlementDimension.InviteMember, ct), host: host);
        Assert.Equal(["FOR SHARE OF e"], recorder.Locks());

        recorder.Clear();
        await _kit.InUnitOfWorkAsync(workspace, (port, _, ct) =>
            port.ReserveAsync(new UsageReservationRequest(QuotaDimension.Seats, UsageAdmission.NewStart, Resource, "lk", 1), ct), host: host);
        Assert.Equal(["usage_accounts FOR NO KEY UPDATE"], recorder.Locks());
        Assert.Equal(1, recorder.Commands.Count(static c => IsRelativeCounterUpdate(c)));

        foreach (var commit in new[] { true, false })
        {
            recorder.Clear();
            await _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => commit ? port.CommitAsync("lk", ct) : port.ReleaseAsync("lk", ct), host: host);
            Assert.Equal(["usage_accounts FOR NO KEY UPDATE", "usage_reservations FOR NO KEY UPDATE"], recorder.Locks());
            Assert.Equal(1, recorder.Commands.Count(static c => IsRelativeCounterUpdate(c)));
            Assert.Equal(1, recorder.Commands.Count(static c => c.StartsWith("UPDATE billing.usage_reservations", StringComparison.Ordinal)
                && c.Contains("WHERE", StringComparison.Ordinal) && c.Contains(".status = @", StringComparison.Ordinal)));
        }

        await AssertLedgerMatchesCountersAsync(workspace);
    }

    /// <summary>A set-based UPDATE of an account whose counters are expressions of themselves (never an absolute value).</summary>
    private static bool IsRelativeCounterUpdate(string sql) =>
        sql.StartsWith("UPDATE billing.usage_accounts", StringComparison.Ordinal)
        && sql.Contains(".reserved + @", StringComparison.Ordinal) && sql.Contains(".committed + @", StringComparison.Ordinal);

    private static PostgresException? Postgres(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is PostgresException p)
            {
                return p;
            }
        }

        return null;
    }

    /// <summary>Records the text of every Billing command, and classifies its row locks.</summary>
    private sealed class SqlRecorder : DbCommandInterceptor
    {
        private readonly List<string> _commands = [];

        public IReadOnlyList<string> Commands
        {
            get
            {
                lock (_commands)
                {
                    return [.. _commands];
                }
            }
        }

        public void Clear()
        {
            lock (_commands)
            {
                _commands.Clear();
            }
        }

        public List<string> Locks() => [.. Commands.Where(static c => c.Contains("FOR SHARE", StringComparison.Ordinal) || c.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal) || c.Contains("FOR UPDATE", StringComparison.Ordinal))
            .Select(static c => c.Contains("FOR SHARE OF e", StringComparison.Ordinal) ? "FOR SHARE OF e"
                : (c.Contains("billing.usage_accounts", StringComparison.Ordinal) ? "usage_accounts " : c.Contains("billing.usage_reservations", StringComparison.Ordinal) ? "usage_reservations " : "other ")
                  + (c.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal) ? "FOR NO KEY UPDATE" : "FOR UPDATE"))];

        private void Add(DbCommand command)
        {
            lock (_commands)
            {
                _commands.Add(command.CommandText);
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Add(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Add(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
