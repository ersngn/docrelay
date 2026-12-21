using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Npgsql;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// B01-T01 trial provisioning (design §5.3; PV-0..PV-7; criteria 1 and 2; invariants I-B1, I-B3, I-B8) on real PostgreSQL 17.8
/// with the runtime roles: the real Worker path for the first delivery, and direct consumer calls in a tenant unit of work for
/// redelivery with a new event id, concurrency and faults. Synthetic data only.
/// </summary>
public sealed class BillingTrialTests(PostgresFixture fixture) : IAsyncLifetime
{
    private BillingTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await BillingTestKit.CreateAsync(fixture, nameof(BillingTrialTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private Task<string> TrialAsync(Guid workspaceId) => Admin.ScalarAsync<string>(_kit.Db, """
        SELECT s.status || '|' || s.provider || '|' || (s.trial_end = s.period_end) || '|' || extract(epoch FROM s.trial_end - s.period_start)::bigint
               || '|' || s.price_id || '|' || e.plan_version_id || '|' || e.active_collection_limit || '/' || e.seat_limit || '/' || e.storage_limit_bytes
               || '|' || (e.features = v.features) || '|' || (s.ended_at IS NULL) || '|' || s.version || '|' || e.version
        FROM billing.subscriptions s
        JOIN billing.entitlements e ON e.workspace_id = s.workspace_id AND e.subscription_id = s.id
        JOIN billing.plan_versions v ON v.id = e.plan_version_id
        WHERE s.workspace_id = $1
        """, workspaceId);

    private Task<List<string>> AccountsAsync(Guid workspaceId) => Admin.ColumnAsync<string>(_kit.Db,
        "SELECT dimension || '|' || committed || '|' || reserved FROM billing.usage_accounts WHERE workspace_id = $1 ORDER BY dimension", workspaceId);

    /// <summary>
    /// PV-0 and PV-1 (criteria 1 and 2): W01 creation → the real Worker's <c>outbox.publish</c> → one <c>event.deliver</c> →
    /// <c>billing.trial-provisioning</c>: a TR workspace gets exactly one internal trial of 336 h on the seeded Professional TR
    /// price, the plan version-1 entitlement snapshot, accounts seats 1 / active collections 0 / storage 0, and the one
    /// owner-seat ledger row; the subscription starts at the database time of provisioning, never before the workspace.
    /// </summary>
    [Fact]
    public async Task PV_0_PV_1_the_real_worker_path_provisions_one_TR_trial_on_the_seeded_price()
    {
        var (_, workspace) = await _kit.WorkspaceAsync("TR");
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await BillingFixtures.RowsAsync(_kit.Db, workspace)); // nothing before the delivery

        Assert.Equal(4, await _kit.DrainWorkerAsync()); // two publish jobs, one delivery job each (B01 trial, U01 audit recorder)
        Assert.Equal("succeeded", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT j.status FROM messaging.jobs j JOIN messaging.outbox_messages m ON m.id = j.resource_id
            WHERE j.workspace_id = $1 AND j.job_type = 'event.deliver' AND m.event_type = 'workspaces.workspace_created'
              AND j.payload->>'consumer' = 'billing.trial-provisioning'
            """, workspace));

        Assert.Equal($"trialing|docrelay|true|{336 * 3600}|{BillingCatalogueSeed.ProfessionalTr}|{BillingCatalogueSeed.ProfessionalV1}|75/3/25000000000|true|true|1|1",
            await TrialAsync(workspace));
        Assert.Equal(["active_collections|0|0", "seats|1|0", "storage_bytes|0|0"], await AccountsAsync(workspace));
        Assert.Equal(["p:seats|1|0|trial_provisioned|seats|"], await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT l.operation_key || '|' || l.committed_delta || '|' || l.reserved_delta || '|' || l.reason_code || '|' || a.dimension || '|' || coalesce(l.reservation_id::text, '')
            FROM billing.usage_ledger l JOIN billing.usage_accounts a ON a.id = l.usage_account_id WHERE l.workspace_id = $1
            """, workspace));
        Assert.True(await Admin.ScalarAsync<bool>(_kit.Db, """
            SELECT s.period_start >= w.created_at AND s.created_at = s.period_start
            FROM billing.subscriptions s JOIN workspace.workspaces w ON w.id = s.workspace_id WHERE s.workspace_id = $1
            """, workspace));
        Assert.Equal((1L, 1L, 3L, 0L, 1L), await BillingFixtures.RowsAsync(_kit.Db, workspace));
    }

    /// <summary>PV-4 (criterion 2, I-B3): DE and US workspaces get the global/USD Professional price; the locale never decides.</summary>
    [Theory]
    [InlineData("DE")]
    [InlineData("US")]
    public async Task PV_4_a_non_TR_country_gets_the_global_USD_price(string country)
    {
        var (_, workspace) = await _kit.WorkspaceAsync(country); // the W01 body keeps locale tr and Europe/Istanbul
        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        Assert.Contains($"|{BillingCatalogueSeed.ProfessionalGlobal}|", await TrialAsync(workspace), StringComparison.Ordinal);
        Assert.Equal("global|USD", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT p.region || '|' || p.currency FROM billing.subscriptions s JOIN billing.prices p ON p.id = s.price_id WHERE s.workspace_id = $1
            """, workspace));
    }

    /// <summary>PV-2 (I-B1): a redelivery with a new event id for a provisioned workspace succeeds and writes nothing.</summary>
    [Fact]
    public async Task PV_2_a_new_event_for_a_provisioned_workspace_is_a_no_op()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        var first = await TrialAsync(workspace);
        for (var i = 0; i < 2; i++)
        {
            var again = await _kit.DeliverAsync(workspace);
            Assert.True(again.IsSuccess);
        }

        Assert.Equal(first, await TrialAsync(workspace));
        Assert.Equal((1L, 1L, 3L, 0L, 1L), await BillingFixtures.RowsAsync(_kit.Db, workspace));
    }

    /// <summary>
    /// PV-3 (I-B1): two concurrent deliveries. T1 provisions and holds its transaction open; T2 passes step 2 (T1 is not committed),
    /// inserts and waits on the unique index (pg_locks); T1 commits; T2 fails with 23505 and rolls back; its retry is step 2's
    /// no-op. Exactly one trial.
    /// </summary>
    [Fact]
    public async Task PV_3_concurrent_deliveries_create_exactly_one_trial_and_the_loser_retries_to_a_no_op()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        Task<Result<bool>>? second = null;
        var first = await _kit.DeliverAsync(workspace, beforeCommit: async () =>
        {
            second = _kit.DeliverAsync(workspace);
            await _kit.WaitForLockWaitAsync(); // T2 blocked on T1's uncommitted unique key
        });
        Assert.True(first.IsSuccess);
        var loser = await Assert.ThrowsAnyAsync<Exception>(() => second!);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, FindPostgres(loser)?.SqlState);

        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess); // the retry
        Assert.Equal((1L, 1L, 3L, 0L, 1L), await BillingFixtures.RowsAsync(_kit.Db, workspace));
    }

    /// <summary>
    /// PV-5 (fail-closed): without a valid regional trial price the delivery fails (the job retries, then dead-letters), nothing
    /// is written, and the gate stays None. The test catalogue state is restored afterwards.
    /// </summary>
    [Fact]
    public async Task PV_5_without_a_regional_price_the_delivery_fails_and_writes_nothing()
    {
        var (_, workspace) = await _kit.WorkspaceAsync("TR");
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.prices SET valid_to = valid_from + interval '1 second' WHERE id = $1", BillingCatalogueSeed.ProfessionalTr);
        try
        {
            var result = await _kit.DeliverAsync(workspace);
            Assert.False(result.IsSuccess);
            Assert.Equal((0L, 0L, 0L, 0L, 0L), await BillingFixtures.RowsAsync(_kit.Db, workspace));
        }
        finally
        {
            await Admin.ExecAsync(_kit.Db, "UPDATE billing.prices SET valid_to = NULL WHERE id = $1", BillingCatalogueSeed.ProfessionalTr);
        }
    }

    /// <summary>PV-6 (I-B1): one internal trial ever. After the trial ended (fixture), a redelivery succeeds with no second trial.</summary>
    [Fact]
    public async Task PV_6_an_ended_trial_is_never_replaced_by_a_second_trial()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.subscriptions SET ended_at = clock_timestamp() WHERE workspace_id = $1", workspace);

        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        Assert.Equal((1L, 1L, 3L, 0L, 1L), await BillingFixtures.RowsAsync(_kit.Db, workspace));

        // The database backs the rule: a second internal trial is refused even if the step-2 check were skipped.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => BillingFixtures.GrantTrialAsync(_kit.Db, workspace, []));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, refused.SqlState);
        Assert.Equal(BillingDbContext.InternalTrialUnique, refused.ConstraintName);
    }

    /// <summary>PV-7 (I-B8): a payload naming another workspace than the verified delivery scope fails and writes nothing anywhere.</summary>
    [Fact]
    public async Task PV_7_a_payload_workspace_other_than_the_delivery_scope_fails_and_writes_nothing()
    {
        var (_, scoped) = await _kit.WorkspaceAsync();
        var (_, other) = await _kit.WorkspaceAsync();
        var result = await _kit.DeliverAsync(scoped, payloadWorkspace: other);
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.DomainValidationFailed, result.Error.Code);
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await BillingFixtures.RowsAsync(_kit.Db, scoped));
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await BillingFixtures.RowsAsync(_kit.Db, other));
    }

    private static PostgresException? FindPostgres(Exception? e)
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
}
