using System.Data.Common;
using DocRelay.Audit.Application;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Audit;

/// <summary>
/// U01-T01 consumer catch-up and backfill verification (design §5.4; test matrix §8 rows BF-1..BF-13) with the real Worker: the
/// metadata reads run on the real <c>docrelay_scheduler</c> login with only its granted columns, the tenant work as the System
/// actor through the normal pipeline as <c>docrelay_app</c>. Historical rows are administrator fixtures (as pre-U01 producers left
/// them); every race is made deterministic with held locks observed in <c>pg_locks</c>, never a sleep. Synthetic data only.
/// </summary>
public sealed class CatchUpTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long HoldLock = 0x5530_31; // the test's commit-hold advisory lock
    private AuditTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await AuditTestKit.CreateAsync(fixture, nameof(CatchUpTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static string Consumer => AuditRecorder.Consumer;

    /// <summary>Historical rows whose ids lie an hour before the database's now, and a cutover 16 minutes before it (settled).</summary>
    private async Task<(DateTimeOffset History, DateTimeOffset Cutover)> TimesAsync()
    {
        var now = await _kit.ClockAsync();
        return (now.AddHours(-1), now.AddMinutes(-16));
    }

    private async Task<List<Guid>> HistoryAsync(Guid workspace, int count, DateTimeOffset at)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            ids.Add(await _kit.OutboxAsync(workspace, AuditTestKit.LegacyPayload(workspace), at.AddSeconds(i)));
        }

        return ids;
    }

    /// <summary>
    /// BF-1 (completion condition): set rows over three workspaces, one of them with a dead publish and one with a failed (retrying)
    /// delivery. The pass is not complete: unpublished 1 with one dead publish, pending 1 (failed is not terminal). After a test-only
    /// repair the condition holds on two passes, and the tenant set check matches inbox ids to audit source ids.
    /// </summary>
    [Fact]
    public async Task BF_1_not_complete_with_a_dead_publish_and_a_retrying_delivery_then_complete_on_two_passes_after_repair()
    {
        var (history, cutover) = await TimesAsync();
        var (_, b) = await _kit.Settings.OtherWorkspaceAsync();
        var (_, c) = await _kit.Settings.OtherWorkspaceAsync();
        foreach (var workspace in new[] { _kit.WorkspaceId, b, c })
        {
            await HistoryAsync(workspace, 2, history);
        }

        var deadPublish = await _kit.OutboxAsync(b, AuditTestKit.LegacyPayload(b), history.AddMinutes(1), status: "pending");
        await _kit.DeadPublishAsync(b, deadPublish);
        var retrying = await _kit.OutboxAsync(c, AuditTestKit.LegacyPayload(c), history.AddMinutes(2));

        Assert.Equal(7, (await _kit.PassAsync()).DeliveriesCreated); // 6 + the retrying row; the pending row is not published
        await Admin.ExecAsync(_kit.Db, """
            UPDATE messaging.jobs SET status = 'failed', last_error_code = 'handler_failed' WHERE idempotency_key = $1;
            """, AuditTestKit.DeliveryKey(retrying));
        await Admin.ExecAsync(_kit.Db, """
            UPDATE messaging.dispatch_queue SET available_at = now() + interval '1 day'
            WHERE job_id = (SELECT id FROM messaging.jobs WHERE idempotency_key = $1)
            """, AuditTestKit.DeliveryKey(retrying));
        await _kit.DrainAsync();

        var blocked = await _kit.PassAsync(cutover);
        Assert.False(blocked.Complete);
        Assert.Equal(8, blocked.Status!.SetTotal);
        Assert.Equal(6, blocked.Status.Count(CatchUpBucket.Recorded, set: true));
        Assert.Equal(1, blocked.Status.Count(CatchUpBucket.Unpublished, set: true));
        Assert.Equal(1, blocked.Status.Count(CatchUpBucket.Pending, set: true));
        Assert.Equal(1, blocked.DeadPublishes);
        Assert.Equal(3, blocked.WorkspacesVerified);

        // Test-only repair (RECON-01 owns the real one): the publish completes, the retry becomes due.
        await Admin.ExecAsync(_kit.Db, "UPDATE messaging.outbox_messages SET status = 'published', published_at = now() WHERE id = $1", deadPublish);
        await Admin.ExecAsync(_kit.Db, """
            UPDATE messaging.dispatch_queue SET available_at = now() WHERE job_id = (SELECT id FROM messaging.jobs WHERE idempotency_key = $1)
            """, AuditTestKit.DeliveryKey(retrying));
        await _kit.CatchUpAndDrainAsync();

        foreach (var pass in new[] { await _kit.PassAsync(cutover), await _kit.PassAsync(cutover) })
        {
            Assert.True(pass.Complete);
            Assert.Equal(8, pass.Status!.Count(CatchUpBucket.Recorded, set: true));
            Assert.Equal((3L, 0L, 0L), (pass.WorkspacesVerified, pass.SetWithoutEffect, pass.EffectWithoutInbox));
            Assert.Equal(pass.Status.AllTotal, pass.Status.All.Values.Sum());
        }

        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(*) FROM messaging.inbox_messages i
            WHERE i.consumer = 'audit.recorder' AND NOT EXISTS (SELECT 1 FROM audit.audit_events a WHERE a.workspace_id = i.workspace_id AND a.source_event_id = i.message_id)
            """));
    }

    /// <summary>
    /// U01-R1 (owner review): a workspace with no row in the cutover set, holding an unrecorded post-cutover event whose publish
    /// job is dead, must still be verified: workspace A has a fully recorded pre-cutover event; workspace B has only that
    /// post-cutover row (plus its recorded W01 creation event). A settled pass is not complete and accounts for the dead publish.
    /// </summary>
    [Theory]
    [InlineData("dead")]
    [InlineData("cancelled")] // focused review R1-m1: a cancelled publish is terminal without success too
    public async Task BF_1b_a_dead_publish_in_a_workspace_outside_the_cutover_set_blocks_completion(string publishStatus)
    {
        var (history, cutover) = await TimesAsync();
        await HistoryAsync(_kit.WorkspaceId, 1, history); // workspace A: one pre-cutover event
        var (_, b) = await _kit.Settings.OtherWorkspaceAsync(); // workspace B: nothing before the cutover
        await _kit.CatchUpAndDrainAsync(); // A's event and both W01 creation events are recorded

        var dead = await _kit.OutboxAsync(b, AuditTestKit.LegacyPayload(b), await _kit.ClockAsync(), status: "pending"); // after C
        await _kit.DeadPublishAsync(b, dead, publishStatus);

        var pass = await _kit.PassAsync(cutover);
        Assert.Equal((1, 1L), (pass.Status!.SetTotal, pass.Status.SetWorkspaces)); // B has no set row
        Assert.Equal(1, pass.Status.Count(CatchUpBucket.Recorded, set: true));
        Assert.Equal(1, pass.Status.Count(CatchUpBucket.Unpublished, set: false));
        Assert.Equal((2L, 2L), (pass.Status.Workspaces, pass.WorkspacesVerified)); // B is verified although outside the set
        Assert.Equal(1L, pass.DeadPublishes);
        Assert.False(pass.Complete);
    }

    /// <summary>
    /// U01-R1 / focused review R1-m2: a dead delivery of an unrecorded post-cutover row, in a workspace with no row in the
    /// cutover set, blocks completion through the all-rows status (no tenant count involved).
    /// </summary>
    [Fact]
    public async Task BF_1c_a_dead_delivery_in_a_workspace_outside_the_cutover_set_blocks_completion()
    {
        var (history, cutover) = await TimesAsync();
        await HistoryAsync(_kit.WorkspaceId, 1, history);
        var (_, b) = await _kit.Settings.OtherWorkspaceAsync();
        await _kit.CatchUpAndDrainAsync();

        var row = await _kit.OutboxAsync(b, AuditTestKit.LegacyPayload(b), await _kit.ClockAsync()); // after C, published
        Assert.Equal(1, (await _kit.PassAsync()).DeliveriesCreated);
        await Admin.ExecAsync(_kit.Db, "UPDATE messaging.jobs SET status = 'dead', last_error_code = 'handler_failed' WHERE idempotency_key = $1",
            AuditTestKit.DeliveryKey(row));

        var pass = await _kit.PassAsync(cutover);
        Assert.Equal((0, 1, 0L), (pass.Status!.Count(CatchUpBucket.Dead, set: true), pass.Status.Count(CatchUpBucket.Dead, set: false), pass.DeadPublishes));
        Assert.Equal((2L, 2L), (pass.Status.Workspaces, pass.WorkspacesVerified));
        Assert.False(pass.Complete);
    }

    /// <summary>
    /// BF-9: the buckets are consistent and every set row is recorded (its inbox row exists), but one audit row was removed by
    /// the superuser fixture: the tenant set check reports it and the pass is not complete.
    /// </summary>
    [Fact]
    public async Task BF_9_consistent_buckets_are_not_complete_when_an_effect_row_is_missing()
    {
        var (history, cutover) = await TimesAsync();
        var ids = await HistoryAsync(_kit.WorkspaceId, 3, history);
        await _kit.CatchUpAndDrainAsync();
        Assert.True((await _kit.PassAsync(cutover)).Complete);

        await Admin.ExecAsync(_kit.Db, $"""
            ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_no_update_delete;
            DELETE FROM audit.audit_events WHERE source_event_id = '{ids[1]}';
            ALTER TABLE audit.audit_events ENABLE ALWAYS TRIGGER audit_events_no_update_delete;
            """);
        var pass = await _kit.PassAsync(cutover);
        Assert.Equal(pass.Status!.SetTotal, pass.Status.Count(CatchUpBucket.Recorded, set: true));
        Assert.Equal(1L, pass.SetWithoutEffect);
        Assert.False(pass.Complete);
    }

    /// <summary>
    /// BF-10: only rows whose id timestamp is before C form the set; a skew row (published before the cutover by an old Worker, no
    /// audit job, id timestamp at or after C) is outside the set but makes missing non-zero over all rows, so not complete.
    /// </summary>
    [Fact]
    public async Task BF_10_the_set_is_defined_by_the_id_timestamp_and_a_skew_row_blocks_completion()
    {
        var (history, cutover) = await TimesAsync();
        await HistoryAsync(_kit.WorkspaceId, 2, history);
        await _kit.CatchUpAndDrainAsync();
        await _kit.DrainAsync(); // the W01 creation's events (after C)
        await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload(_kit.WorkspaceId), cutover.AddSeconds(1)); // the skew row

        var status = await _kit.Queries.StatusAsync(AuditTestKit.Subscription, cutover, Ct);
        Assert.Equal(2, status.SetTotal);
        Assert.Equal(2, status.Count(CatchUpBucket.Recorded, set: true));
        Assert.Equal(1, status.Count(CatchUpBucket.Missing, set: false));
        Assert.Equal(0, status.Count(CatchUpBucket.Missing, set: true));
        var perfect = new CatchUpVerificationTotals(status.Workspaces, false, 2, 0, 0);
        Assert.False(CatchUpVerdict.IsComplete(status, perfect, await _kit.ClockAsync(), cutover));

        await _kit.CatchUpAndDrainAsync(); // the skew row is delivered as normal consumption
        Assert.True((await _kit.PassAsync(cutover)).Complete);
    }

    /// <summary>BF-2 (restart): a fault after two of five job inserts rolls the whole command back; two reruns give five rows, no duplicates.</summary>
    [Fact]
    public async Task BF_2_a_fault_mid_command_rolls_back_and_reruns_create_each_delivery_once()
    {
        var (history, _) = await TimesAsync();
        var ids = await HistoryAsync(_kit.WorkspaceId, 5, history);
        var failing = new NthStatementFailure("ON CONFLICT (workspace_id, idempotency_key) DO NOTHING", 3);
        var faulty = _kit.CustomWorker(services => services.ConfigureDbContext<MessagingDbContext>((_, o) => o.AddInterceptors(failing)));

        var faulted = await _kit.PassAsync(worker: faulty);
        Assert.Equal((1, 0, 1), (failing.Failures, faulted.DeliveriesCreated, faulted.WorkspacesFailed));
        Assert.Empty(await Admin.ColumnAsync<Guid>(_kit.Db, "SELECT id FROM messaging.jobs WHERE resource_id = ANY ($1)", ids.ToArray()));

        Assert.Equal(5, (await _kit.PassAsync()).DeliveriesCreated);
        Assert.Equal(0, (await _kit.PassAsync()).DeliveriesCreated);
        await _kit.DrainAsync();
        Assert.Equal(5L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM audit.audit_events WHERE source_event_id = ANY ($1)", ids.ToArray()));
        Assert.Equal(5L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM messaging.jobs WHERE resource_id = ANY ($1)", ids.ToArray()));
        Assert.Equal(5L, await Admin.ScalarAsync<long>(_kit.Db,
            "SELECT count(*) FROM messaging.dispatch_queue q JOIN messaging.jobs j ON j.id = q.job_id WHERE j.resource_id = ANY ($1)", ids.ToArray()));
    }

    /// <summary>
    /// BF-3, catch-up first: the command's job insert is held inside its COMMIT; a publish of the same row inserts the same key and
    /// waits on the unique index; on release the publish fails with 23505 and retries, and the retry skips the key. One job, one
    /// pointer, one inbox row, one audit row; the publish took one more attempt.
    /// </summary>
    [Fact]
    public async Task BF_3_catch_up_first_publish_retries_and_skips_the_key()
    {
        var (history, _) = await TimesAsync();
        var row = (await HistoryAsync(_kit.WorkspaceId, 1, history))[0];
        await _kit.DrainAsync();
        await _kit.QueuedPublishAsync(_kit.WorkspaceId, row);
        await InstallCommitHoldAsync(AuditTestKit.DeliveryKey(row));

        Task<int>? publish = null;
        var pass = await CommitHold.RunAsync(_kit.Db.AdminConnectionString, HoldLock, DatabaseRoles.Runtime, () => _kit.PassAsync(), async (_, _) =>
        {
            publish = _kit.DrainAsync(); // claims the publish job; its insert waits on the held key
            await _kit.Settings.Workspaces.WaitForLockWaitersAsync("transactionid", 1, DatabaseRoles.Runtime);
        }, Ct);
        Assert.Equal(1, (await pass).DeliveriesCreated);
        await publish!; // the publish attempt failed with 23505 and was scheduled for retry

        await Admin.ExecAsync(_kit.Db, "UPDATE messaging.dispatch_queue SET available_at = now() WHERE status = 'queued'"); // the retry's backoff
        await _kit.DrainAsync();
        await AssertConvergedAsync(row);
        Assert.Equal(2, await Admin.ScalarAsync<int>(_kit.Db, """
            SELECT q.attempt_count FROM messaging.dispatch_queue q JOIN messaging.jobs j ON j.id = q.job_id
            WHERE j.idempotency_key = 'outbox:' || replace($1::text, '-', '')
            """, row));
    }

    /// <summary>
    /// BF-3, publish first: the publish's delivery-job insert is held inside its COMMIT; the catch-up command (the row looks missing)
    /// inserts the same key and waits; on release its <c>ON CONFLICT DO NOTHING</c> returns no row, so it creates no job and no pointer.
    /// </summary>
    [Fact]
    public async Task BF_3_publish_first_the_command_creates_no_job_and_no_pointer()
    {
        var (history, _) = await TimesAsync();
        var row = (await HistoryAsync(_kit.WorkspaceId, 1, history))[0];
        await _kit.DrainAsync();
        await _kit.QueuedPublishAsync(_kit.WorkspaceId, row);
        await InstallCommitHoldAsync(AuditTestKit.DeliveryKey(row));

        Task<CatchUpPassReport>? pass = null;
        var drain = await CommitHold.RunAsync(_kit.Db.AdminConnectionString, HoldLock, DatabaseRoles.Runtime, () => _kit.DrainAsync(), async (_, _) =>
        {
            pass = _kit.PassAsync();
            await _kit.Settings.Workspaces.WaitForLockWaitersAsync("transactionid", 1, DatabaseRoles.Runtime);
        }, Ct);
        await drain;
        Assert.Equal(0, (await pass!).DeliveriesCreated);

        await _kit.DrainAsync();
        await AssertConvergedAsync(row);
    }

    /// <summary>
    /// BF-6: while another Worker holds the pass lock, a pass does not run; two commands for one workspace serialize on the
    /// per-workspace lock: one creates every job, the other none, no duplicates and no pointer conflicts.
    /// </summary>
    [Fact]
    public async Task BF_6_one_pass_at_a_time_and_commands_serialize_per_workspace()
    {
        var (history, _) = await TimesAsync();
        var ids = await HistoryAsync(_kit.WorkspaceId, 4, history);
        await using var admin = await _kit.Settings.Workspaces.OpenAdminAsync();
        await WorkspaceTestKit.AdvisoryAsync(admin, "pg_advisory_lock", CatchUpQueries.PassLockNamespace, 0);
        Assert.False((await _kit.PassAsync()).Ran);
        await WorkspaceTestKit.AdvisoryAsync(admin, "pg_advisory_unlock", CatchUpQueries.PassLockNamespace, 0);

        await using var transaction = await admin.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1, hashtext($2))", admin, transaction))
        {
            hold.Parameters.Add(new NpgsqlParameter { Value = CatchUpQueries.LockNamespace });
            hold.Parameters.Add(new NpgsqlParameter { Value = $"{_kit.WorkspaceId:D}:{Consumer}" });
            await hold.ExecuteNonQueryAsync(Ct);
        }

        var first = _kit.SendAsync(new ScheduleCatchUpCommand(_kit.WorkspaceId, Consumer));
        var second = _kit.SendAsync(new ScheduleCatchUpCommand(_kit.WorkspaceId, Consumer));
        await _kit.Settings.Workspaces.WaitForLockWaitersAsync("advisory", 2, DatabaseRoles.Runtime);
        await transaction.RollbackAsync(Ct);

        var created = new[] { (await first).Value, (await second).Value }.Order().ToArray();
        Assert.Equal([0, 4], created);
        Assert.Equal(4L, await Admin.ScalarAsync<long>(_kit.Db,
            "SELECT count(*) FROM messaging.dispatch_queue q JOIN messaging.jobs j ON j.id = q.job_id WHERE j.resource_id = ANY ($1)", ids.ToArray()));
    }

    /// <summary>
    /// BF-8: the catch-up requests enter a workspace only for the System actor, a subscribed consumer and a workspace the scheduler
    /// connection shows work for; otherwise the same NotFound, and nothing is written.
    /// </summary>
    [Fact]
    public async Task BF_8_the_authorizer_requires_the_system_actor_a_subscription_and_database_verified_work()
    {
        await _kit.CatchUpAndDrainAsync(); // nothing missing any more
        var cutover = await _kit.ClockAsync();
        var jobs = await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM messaging.jobs");

        Assert.Equal(ErrorCodes.NotFound, (await _kit.SendAsync(new ScheduleCatchUpCommand(_kit.WorkspaceId, Consumer))).Error.Code);
        Assert.Equal(ErrorCodes.NotFound, (await _kit.QueryAsync(new VerifyCatchUpQuery(Guid.CreateVersion7(), Consumer, cutover))).Error.Code);
        Assert.Equal(ErrorCodes.NotFound, (await _kit.SendAsync(new ScheduleCatchUpCommand(_kit.WorkspaceId, "billing.trial-provisioning"))).Error.Code);
        Assert.True((await _kit.QueryAsync(new VerifyCatchUpQuery(_kit.WorkspaceId, Consumer, cutover))).IsSuccess); // control

        var (history, _) = await TimesAsync();
        await HistoryAsync(_kit.WorkspaceId, 1, history); // now there is work, but not for these actors
        var services = _kit.Worker().Services;
        var authorizer = new CatchUpAuthorizer(services.GetRequiredService<CatchUpQueries>(), services.GetServices<CatchUpSubscription>());
        foreach (var actor in new ICurrentActor[] { new Actor(ActorAudience.Business), new Actor(ActorAudience.System) })
        {
            var decision = await authorizer.AuthorizeAsync(new ScheduleCatchUpCommand(_kit.WorkspaceId, Consumer), actor, Ct);
            Assert.False(decision.IsAllowed);
        }

        Assert.Equal(jobs, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM messaging.jobs"));
    }

    /// <summary>BF-12: a catch-up job has the publish path's shape (type, resource, key, payload) and completes.</summary>
    [Fact]
    public async Task BF_12_a_catch_up_job_has_the_publish_jobs_shape_and_completes()
    {
        await _kit.DrainAsync(); // the W01 creation: publish created an audit delivery job
        var (history, _) = await TimesAsync();
        var row = (await HistoryAsync(_kit.WorkspaceId, 1, history))[0];
        await _kit.CatchUpAndDrainAsync();

        var shapes = await Admin.ColumnAsync<string>(_kit.Db, """
            SELECT j.job_type || '|' || (j.resource_id = m.id) || '|' || (j.idempotency_key = 'deliver:' || replace(m.id::text, '-', '') || ':audit.recorder')
                   || '|' || j.payload::text || '|' || j.status
            FROM messaging.jobs j JOIN messaging.outbox_messages m ON m.id = j.resource_id
            WHERE j.workspace_id = $1 AND j.job_type = 'event.deliver' AND j.idempotency_key LIKE '%:audit.recorder'
            """, _kit.WorkspaceId);
        Assert.Equal(2, shapes.Count); // one from publish, one from the catch-up
        Assert.Single(shapes.Distinct());
        Assert.Equal("event.deliver|true|true|{\"consumer\": \"audit.recorder\"}|succeeded", shapes[0]);
        Assert.Single(await Admin.ColumnAsync<Guid>(_kit.Db, "SELECT id FROM audit.audit_events WHERE source_event_id = $1", row));
    }

    /// <summary>BF-13: verification pages through every set workspace (page size 2, five workspaces); the counts agree.</summary>
    [Fact]
    public async Task BF_13_verification_is_uncapped_and_covers_every_set_workspace()
    {
        var (history, cutover) = await TimesAsync();
        var workspaces = new List<Guid> { _kit.WorkspaceId };
        for (var i = 0; i < 4; i++)
        {
            workspaces.Add((await _kit.Settings.OtherWorkspaceAsync()).WorkspaceId);
        }

        foreach (var workspace in workspaces)
        {
            await HistoryAsync(workspace, 1, history);
        }

        await _kit.CatchUpAndDrainAsync();
        var pass = await _kit.PassAsync(cutover, verificationPage: 2);
        Assert.Equal((5L, 5L, 5L), (pass.Status!.SetWorkspaces, pass.Status.Workspaces, pass.WorkspacesVerified));
        Assert.True(pass.Complete);
    }

    /// <summary>BF-5: malformed history (tenant mismatch, unknown action, schema version 2) dead-letters: dead = 3, no rows.</summary>
    [Fact]
    public async Task BF_5_malformed_history_is_counted_dead_and_writes_nothing()
    {
        await _kit.DrainAsync(); // the W01 creation's own event
        var (history, cutover) = await TimesAsync();
        await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload(Guid.CreateVersion7()), history);
        await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload("workspace.deleted", _kit.WorkspaceId, Guid.CreateVersion7(), "workspace",
            _kit.WorkspaceId, history), history.AddSeconds(1));
        await _kit.OutboxAsync(_kit.WorkspaceId, AuditTestKit.LegacyPayload(_kit.WorkspaceId), history.AddSeconds(2), schemaVersion: 2);
        var before = await _kit.AuditCountAsync();

        await _kit.CatchUpAndDrainAsync(maxAttempts: 1);
        var pass = await _kit.PassAsync(cutover);
        Assert.Equal(3, pass.Status!.Count(CatchUpBucket.Dead, set: true));
        Assert.False(pass.Complete);
        Assert.Equal(before, await _kit.AuditCountAsync());
    }

    /// <summary>
    /// BF-4: the real scheduler login sees only the subscribed pair's metadata: payloads refused; other event types, consumers and
    /// jobs invisible, also with <c>app.workspace_id</c> set; <c>docrelay_app</c> sees no other workspace's metadata.
    /// </summary>
    [Fact]
    public async Task BF_4_the_scheduler_reads_only_the_subscribed_metadata()
    {
        await _kit.DrainAsync(); // workspace_created rows, billing deliveries and inbox rows exist now
        var (_, other) = await _kit.Settings.OtherWorkspaceAsync();
        await _kit.DrainAsync();
        var scheduler = _kit.Db.SchedulerConnectionString;
        foreach (var scope in new Guid?[] { null, _kit.WorkspaceId })
        {
            Assert.Equal(0L, await RoleSql.ScalarAsync(scheduler, "SELECT count(*) FROM messaging.outbox_messages WHERE event_type <> 'audit.audit_requested'", workspace: scope));
            Assert.Equal(0L, await RoleSql.ScalarAsync(scheduler, "SELECT count(*) FROM messaging.inbox_messages WHERE consumer <> 'audit.recorder'", workspace: scope));
            Assert.Equal(0L, await RoleSql.ScalarAsync(scheduler, "SELECT count(*) FROM messaging.jobs WHERE job_type <> 'event.deliver' OR idempotency_key NOT LIKE '%:audit.recorder'", workspace: scope));
            Assert.Equal(2L, await RoleSql.ScalarAsync(scheduler, "SELECT count(*) FROM messaging.outbox_messages", workspace: scope)); // both workspaces
            await RoleSql.AssertDeniedAsync(scheduler, "SELECT payload FROM messaging.outbox_messages", workspace: scope);
        }

        Assert.True(await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM messaging.outbox_messages WHERE event_type <> 'audit.audit_requested'") > 0);
        Assert.Equal(0L, await RoleSql.ScalarAsync(_kit.Db.RuntimeConnectionString, "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1",
            workspace: _kit.WorkspaceId, values: [other]));
    }

    /// <summary>
    /// The effect check under a concurrent delivery (code review M-2; owner condition "concurrent publishing"): a delivery that
    /// commits its inbox row and its audit row atomically between the check's first effect read and its inbox read is counted
    /// consistently: no inbox row without its effect and no effect without its inbox row. Negative control: reading the effects
    /// once (before or after the inbox) instead of around it.
    /// </summary>
    [Fact]
    public async Task BF_9b_a_delivery_committed_between_the_verification_reads_is_counted_consistently()
    {
        var (history, cutover) = await TimesAsync();
        await HistoryAsync(_kit.WorkspaceId, 2, history);
        await _kit.CatchUpAndDrainAsync();
        var late = Guid.CreateVersion7(history.AddMinutes(5)); // a set row whose delivery lands during the check
        var interleave = new Interleave(() => Admin.ExecAsync(_kit.Db, $"""
            INSERT INTO messaging.inbox_messages (id, workspace_id, consumer, message_id)
            VALUES ('{Guid.CreateVersion7()}', '{_kit.WorkspaceId}', 'audit.recorder', '{late}');
            INSERT INTO audit.audit_events (id, workspace_id, source_event_id, actor_type, actor_id, action_code, resource_type, resource_id, outcome, correlation_id, occurred_at)
            VALUES ('{Guid.CreateVersion7()}', '{_kit.WorkspaceId}', '{late}', 'user', '{Guid.CreateVersion7()}', 'workspace.updated', 'workspace',
                    '{_kit.WorkspaceId}', 'success', '{Guid.CreateVersion7()}', now());
            """));
        var worker = _kit.CustomWorker(services =>
        {
            var original = services.Single(static d => d.ServiceType == typeof(DocRelay.BuildingBlocks.Application.Messaging.IConsumerEffectVerifier));
            services.Remove(original);
            services.AddScoped<DocRelay.BuildingBlocks.Application.Messaging.IConsumerEffectVerifier>(sp => new InterleavingVerifier(
                (DocRelay.BuildingBlocks.Application.Messaging.IConsumerEffectVerifier)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), interleave));
        });

        var result = await _kit.QueryAsync(new VerifyCatchUpQuery(_kit.WorkspaceId, Consumer, cutover), worker);
        Assert.Equal(2, interleave.Runs); // two effect reads; the delivery committed after the first
        Assert.Equal((3L, 0L, 0L), (result.Value.SetInbox, result.Value.SetWithoutEffect, result.Value.EffectWithoutInbox));
    }

    private async Task AssertConvergedAsync(Guid row)
    {
        Assert.Equal("1|1|1|1", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT (SELECT count(*) FROM messaging.jobs WHERE idempotency_key = 'deliver:' || replace($1::text, '-', '') || ':audit.recorder')
                   || '|' || (SELECT count(*) FROM messaging.dispatch_queue q JOIN messaging.jobs j ON j.id = q.job_id
                              WHERE j.idempotency_key = 'deliver:' || replace($1::text, '-', '') || ':audit.recorder')
                   || '|' || (SELECT count(*) FROM messaging.inbox_messages WHERE consumer = 'audit.recorder' AND message_id = $1)
                   || '|' || (SELECT count(*) FROM audit.audit_events WHERE source_event_id = $1)
            """, row));
    }

    /// <summary>A test-only deferred trigger that holds a COMMIT inserting <paramref name="key"/> on the commit-hold lock.</summary>
    private Task InstallCommitHoldAsync(string key) => Admin.ExecAsync(_kit.Db, $"""
        CREATE FUNCTION public.u01_commit_hold() RETURNS trigger LANGUAGE plpgsql AS $hold$
        BEGIN PERFORM pg_advisory_lock_shared({HoldLock}); PERFORM pg_advisory_unlock_shared({HoldLock}); RETURN NULL; END $hold$;
        CREATE CONSTRAINT TRIGGER u01_commit_hold AFTER INSERT ON messaging.jobs DEFERRABLE INITIALLY DEFERRED
          FOR EACH ROW WHEN (NEW.idempotency_key = '{key}') EXECUTE FUNCTION public.u01_commit_hold();
        """);

    /// <summary>Counts the effect reads and runs its action once, after the first.</summary>
    private sealed class Interleave(Func<Task> action)
    {
        public int Runs { get; private set; }

        public async Task OnceAsync()
        {
            if (Runs++ == 0)
            {
                await action();
            }
        }
    }

    private sealed class InterleavingVerifier(DocRelay.BuildingBlocks.Application.Messaging.IConsumerEffectVerifier inner, Interleave interleave)
        : DocRelay.BuildingBlocks.Application.Messaging.IConsumerEffectVerifier
    {
        public string Consumer => inner.Consumer;

        public async Task<IReadOnlySet<Guid>> ReadSourceEventIdsAsync(CancellationToken cancellationToken)
        {
            var ids = await inner.ReadSourceEventIdsAsync(cancellationToken);
            await interleave.OnceAsync();
            return ids;
        }
    }

    private sealed class Actor(ActorAudience audience) : ICurrentActor
    {
        public bool IsAuthenticated => true;

        public ActorAudience Audience => audience;

        public string? SubjectId => "test-actor";
    }

    /// <summary>Fails the <paramref name="n"/>-th reader statement containing <paramref name="marker"/> (a fault mid-command).</summary>
    private sealed class NthStatementFailure(string marker, int n) : DbCommandInterceptor
    {
        private int _seen;

        public int Failures { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(marker, StringComparison.Ordinal) && Interlocked.Increment(ref _seen) == n)
            {
                Failures++;
                throw new InvalidOperationException("Injected statement failure (test).");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
