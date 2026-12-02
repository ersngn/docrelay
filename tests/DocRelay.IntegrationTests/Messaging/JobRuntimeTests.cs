using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// F04 acceptance and ADR-016 §4/§5 fencing and recovery on PostgreSQL with the real runtime and scheduler roles.
/// Test names carry their ADR-016 (Q) / ADR-014 F04 amendment (U) ids.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class JobRuntimeTests(PostgresFixture fixture) : IAsyncLifetime
{
    // Per-test database (xUnit creates a class instance per test): the dispatch queue is global by design
    // (ADR-016), so a test sees only its own pointers (D01 test infrastructure reliability).
    private IsolatedDatabase db = null!;

    private readonly Guid _wa = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(JobRuntimeTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
    }

    // Each item is disposed even if an earlier one fails; null when initialization stopped before creating it.
    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Count(string table, string where = "workspace_id = $1") =>
        _h.AdminScalarAsync($"SELECT count(*) FROM messaging.{table} WHERE {where}", _wa);

    // ---------- F04 acceptance criteria ----------

    [Fact]
    public async Task F04_1_rollback_leaves_no_outbox_job_pointer_reservation_or_business_row()
    {
        _h.Faults.FailAfterWrites = true;
        var failed = await _h.CreateParentAsync(_wa, "rolled-back", "k-rollback-000000001");
        _h.Faults.FailAfterWrites = false;

        Assert.False(failed.IsSuccess);
        Assert.Equal(0L, await Count("outbox_messages"));
        Assert.Equal(0L, await Count("jobs"));
        Assert.Equal(0L, await Count("idempotency_requests"));
        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = $1", _wa));
        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE workspace_id = $1", _wa));

        var ok = await _h.CreateParentAsync(_wa, "committed", "k-commit-0000000001");
        Assert.True(ok.IsSuccess);
        Assert.Equal(1L, await Count("outbox_messages"));
        Assert.Equal(1L, await Count("jobs"));
        Assert.Equal(1L, await _h.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = $1", _wa));
    }

    [Fact]
    public async Task F04_2_event_is_delivered_once_and_a_redelivery_produces_no_second_effect()
    {
        var parent = (await _h.CreateParentAsync(_wa, "delivered", "k-deliver-000000001")).Value;
        await _h.DrainAsync();

        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
        Assert.Equal(1L, await Count("inbox_messages"));
        Assert.Equal(1L, await Count("outbox_messages", "workspace_id = $1 AND status = 'published'"));
        Assert.Equal(0L, await Count("jobs", "workspace_id = $1 AND status <> 'succeeded'"));

        // Force a redelivery of the same event (as after an ambiguous crash): job and pointer back to queued.
        await _h.AdminExecAsync("UPDATE messaging.jobs SET status = 'queued' WHERE workspace_id = $1 AND job_type = 'event.deliver'", _wa);
        await _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET status = 'queued', attempt_count = 1 WHERE workspace_hint_id = $1 AND job_id IN (SELECT id FROM messaging.jobs WHERE job_type = 'event.deliver')", _wa);
        await _h.DrainAsync();

        Assert.Equal(1L, await _h.ChildrenOfAsync(parent)); // no second business effect
        Assert.Equal(1L, await Count("inbox_messages"));
        Assert.Equal(0L, await Count("jobs", "workspace_id = $1 AND status <> 'succeeded'"));
    }

    [Fact]
    public async Task F04_3_Q12_crashed_worker_lease_expires_and_another_worker_completes_once()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var a = await _h.ClaimAsync(delivery);
        Assert.Equal(StartJobResult.Started, (await _h.SendWorkerAsync(new StartJobCommand(a))).Value.Result);
        // Worker A "crashes" here. While its lease is live, nobody else can claim the pointer.
        Assert.Equal(0, (await _h.Orchestrator.RunOnceAsync(Ct)).Claimed);

        await _h.ExpireLeasesAsync(_wa);
        await _h.DrainAsync();

        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
        Assert.Equal(("succeeded", 2), ((await _h.JobStateAsync(delivery)).Status, (await _h.JobStateAsync(delivery)).Fence));
        Assert.Equal("succeeded", await _h.PointerStatusAsync(delivery));
        // A's late completion with its old token is rejected and changes nothing.
        Assert.False((await _h.SendWorkerAsync(new CompleteJobCommand(a, JobCompletionKind.Succeeded))).IsSuccess);
        Assert.False(await _h.Queue.CompleteAsync(a, JobStatus.Succeeded, Ct));
        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task F04_4_Q17_poison_job_is_dead_lettered_with_only_a_redacted_code()
    {
        await using var h = MessagingHarness.Create(db, options: new JobRuntimeOptions { MaxAttempts = 2 });
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        h.Faults.PoisonConsumer = true;
        var parent = (await h.CreateParentAsync(ws, "poison", "k-poison-0000000001")).Value;
        await h.DrainAsync();

        var delivery = await h.AdminGuidAsync("SELECT id FROM messaging.jobs WHERE workspace_id = $1 AND job_type = 'event.deliver'", ws);
        var state = await h.JobStateAsync(delivery);
        Assert.Equal("dead", state.Status);
        Assert.Equal(JobErrorCodes.HandlerFailed, state.Code);
        Assert.Equal("dead", await h.PointerStatusAsync(delivery));
        Assert.Equal(0L, await h.ChildrenOfAsync(parent));
        Assert.Equal(0L, await h.AdminScalarAsync("""
            SELECT count(*) FROM messaging.jobs WHERE workspace_id = $1
              AND (coalesce(last_error_code, '') LIKE '%example.test%' OR payload::text LIKE '%token=%')
            """, ws));
    }

    // ---------- Q28-Q30: attempt fence ----------

    [Fact]
    public async Task Q28_first_claim_starts_from_the_documented_defaults()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        Assert.Equal(("queued", 0, 1L), ((await _h.JobStateAsync(delivery)).Status, (await _h.JobStateAsync(delivery)).Fence, (await _h.JobStateAsync(delivery)).Version));

        var pointer = await _h.ClaimAsync(delivery);
        Assert.Equal(1, pointer.Attempt);
        var start = await _h.SendWorkerAsync(new StartJobCommand(pointer));

        Assert.Equal(StartJobResult.Started, start.Value.Result);
        var state = await _h.JobStateAsync(delivery);
        Assert.Equal(("running", 1, 2L), (state.Status, state.Fence, state.Version));
    }

    [Fact]
    public async Task Q29_repeated_StartJob_with_the_same_claim_does_not_advance_the_fence()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var pointer = await _h.ClaimAsync(delivery);
        var first = await _h.SendWorkerAsync(new StartJobCommand(pointer));
        var before = await _h.JobStateAsync(delivery);
        var second = await _h.SendWorkerAsync(new StartJobCommand(pointer));

        Assert.Equal(StartJobResult.Started, first.Value.Result);
        Assert.Equal(StartJobResult.AlreadyStarted, second.Value.Result);
        Assert.Equal(first.Value.Descriptor, second.Value.Descriptor);
        Assert.Equal(before, await _h.JobStateAsync(delivery));
        Assert.Equal(0L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task Q30_Q21_newer_attempt_supersedes_the_older_worker()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var a = await _h.ClaimAsync(delivery);
        await _h.SendWorkerAsync(new StartJobCommand(a));
        await _h.ExpireLeasesAsync(_wa);
        var b = await _h.ClaimAsync(delivery);
        Assert.Equal(2, b.Attempt);
        Assert.Equal(StartJobResult.Started, (await _h.SendWorkerAsync(new StartJobCommand(b))).Value.Result);

        Assert.False((await _h.SendWorkerAsync(new StartJobCommand(a))).IsSuccess); // lease replaced: denied at authorization
        Assert.False((await _h.SendWorkerAsync(new CompleteJobCommand(a, JobCompletionKind.Succeeded))).IsSuccess);
        Assert.Equal(0L, await _h.ChildrenOfAsync(parent));

        Assert.Equal(CompleteJobResult.Completed, (await _h.SendWorkerAsync(new CompleteJobCommand(b, JobCompletionKind.Succeeded))).Value.Result);
        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
    }

    // ---------- Q20 / U18 / U19: lease re-verification under the job row lock ----------

    [Fact]
    public async Task Q20_reclaim_before_the_new_start_rejects_the_old_completion()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var a = await _h.ClaimAsync(delivery);
        await _h.SendWorkerAsync(new StartJobCommand(a));
        await _h.ExpireLeasesAsync(_wa);
        var b = await _h.ClaimAsync(delivery); // B has NOT started: the job fence is still A's attempt

        var late = await _h.SendWorkerAsync(new CompleteJobCommand(a, JobCompletionKind.Succeeded));

        Assert.False(late.IsSuccess);
        Assert.Equal(0L, await _h.ChildrenOfAsync(parent));
        Assert.Equal(("running", 1), ((await _h.JobStateAsync(delivery)).Status, (await _h.JobStateAsync(delivery)).Fence));
        Assert.Equal(StartJobResult.Started, (await _h.SendWorkerAsync(new StartJobCommand(b))).Value.Result);
        Assert.Equal(CompleteJobResult.Completed, (await _h.SendWorkerAsync(new CompleteJobCommand(b, JobCompletionKind.Succeeded))).Value.Result);
        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task U18_U19_lease_lost_under_the_lock_rolls_back_inbox_and_effect()
    {
        var leases = new ScriptedLeases();
        await using var h = MessagingHarness.Create(db, leases: leases);
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var (parent, delivery) = await h.ParentWithQueuedDeliveryAsync(ws);
        var pointer = await h.ClaimAsync(delivery);
        await h.SendWorkerAsync(new StartJobCommand(pointer));

        // CompleteJob: call 1 = authorizer (held), call 2 = re-verification under the lock (forced lost).
        leases.LoseOnCall.Add(leases.Calls + 2);
        var completion = await h.SendWorkerAsync(new CompleteJobCommand(pointer, JobCompletionKind.Succeeded));

        Assert.False(completion.IsSuccess);
        Assert.Equal(ErrorCodes.StateConflict, completion.Error.Code);
        Assert.Equal(0L, await h.ChildrenOfAsync(parent));
        Assert.Equal(0L, await h.AdminScalarAsync("SELECT count(*) FROM messaging.inbox_messages WHERE workspace_id = $1", ws));
        Assert.Equal("running", (await h.JobStateAsync(delivery)).Status);
    }

    [Fact]
    public async Task Q22_first_worker_commits_first_and_the_reclaim_reconciles()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var a = await _h.ClaimAsync(delivery);
        await _h.SendWorkerAsync(new StartJobCommand(a));
        Assert.Equal(CompleteJobResult.Completed, (await _h.SendWorkerAsync(new CompleteJobCommand(a, JobCompletionKind.Succeeded))).Value.Result);
        await _h.ExpireLeasesAsync(_wa); // A crashed before completing the pointer
        var b = await _h.ClaimAsync(delivery);

        var start = await _h.SendWorkerAsync(new StartJobCommand(b));

        Assert.Equal(StartJobResult.AlreadyTerminal, start.Value.Result);
        Assert.Equal(JobStatus.Succeeded, start.Value.Status);
        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task Q23_Q33_crash_after_tenant_commit_is_reconciled_without_a_repeated_effect()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        _h.Orchestrator.SkipQueueCompletion = p => p.JobId == delivery;
        await _h.Orchestrator.RunOnceAsync(Ct);
        _h.Orchestrator.SkipQueueCompletion = null;
        var before = await _h.JobStateAsync(delivery);
        Assert.Equal("succeeded", before.Status);
        Assert.Equal("running", await _h.PointerStatusAsync(delivery));

        await _h.ExpireLeasesAsync(_wa);
        var report = await _h.Orchestrator.RunOnceAsync(Ct);

        Assert.Equal(1, report.Reconciled);
        Assert.Equal("succeeded", await _h.PointerStatusAsync(delivery));
        Assert.Equal(before, await _h.JobStateAsync(delivery)); // no fence or version movement
        Assert.Equal(1L, await _h.ChildrenOfAsync(parent));
        Assert.Equal(1L, await Count("inbox_messages"));
    }

    // ---------- Q14 / Q24 / Q31 / Q32: exhausted pointers and fenced finalization ----------

    private async Task<Guid> ExhaustAsync(Guid delivery, bool started)
    {
        // Simulate the last claim (attempt = max) whose lease expired; optionally it had reached StartJob.
        await _h.AdminExecAsync($"""
            UPDATE messaging.dispatch_queue SET status = 'running', attempt_count = max_attempts, lease_token = gen_random_uuid(),
                   lease_until = now() - interval '1 second' WHERE job_id = $1
            """, delivery);
        await _h.AdminExecAsync(started
            ? "UPDATE messaging.jobs SET status = 'running', attempt_fence = 8 WHERE id = $1"
            : "UPDATE messaging.jobs SET status = 'failed', attempt_fence = 7 WHERE id = $1", delivery);
        return delivery;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Q14_Q32_exhausted_pointer_is_finalized_dead_including_never_started_attempts(bool started)
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        await ExhaustAsync(delivery, started);

        Assert.DoesNotContain(await _h.Queue.ClaimEligibleAsync(Ct), p => p.JobId == delivery); // never executed
        var report = await _h.Orchestrator.RunOnceAsync(Ct);

        Assert.Equal(1, report.DeadLettered);
        var state = await _h.JobStateAsync(delivery);
        Assert.Equal(("dead", 8, JobErrorCodes.AttemptsExhausted), (state.Status, state.Fence, state.Code));
        Assert.Equal("dead", await _h.PointerStatusAsync(delivery));
        Assert.Equal(0L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task Q32c_finalize_for_an_older_attempt_is_superseded()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var pointer = await _h.ClaimAsync(delivery);
        await _h.AdminExecAsync("UPDATE messaging.jobs SET attempt_fence = 5 WHERE id = $1", delivery);

        var outcome = await _h.SendWorkerAsync(new FinalizeDeadJobCommand(pointer, JobErrorCodes.HandlerFailed));

        Assert.Equal(CompleteJobResult.Superseded, outcome.Value.Result);
        Assert.Equal("queued", (await _h.JobStateAsync(delivery)).Status);
    }

    [Fact]
    public async Task Q31_stale_finalizer_after_lease_replacement_rolls_back()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        await ExhaustAsync(delivery, started: true);
        var f1 = (await _h.Queue.ClaimExhaustedAsync(Ct)).Single(p => p.JobId == delivery);
        await _h.ExpireLeasesAsync(_wa);
        var f2 = (await _h.Queue.ClaimExhaustedAsync(Ct)).Single(p => p.JobId == delivery);

        var stale = await _h.SendWorkerAsync(new FinalizeDeadJobCommand(f1, JobErrorCodes.AttemptsExhausted));
        Assert.False(stale.IsSuccess);
        Assert.Equal("running", (await _h.JobStateAsync(delivery)).Status);

        var current = await _h.SendWorkerAsync(new FinalizeDeadJobCommand(f2, JobErrorCodes.AttemptsExhausted));
        Assert.Equal(CompleteJobResult.Completed, current.Value.Result);
        Assert.True(await _h.Queue.CompleteAsync(f2, JobStatus.Dead, Ct));
        Assert.False(await _h.Queue.CompleteAsync(f1, JobStatus.Dead, Ct));
        Assert.Equal(("dead", "dead"), ((await _h.JobStateAsync(delivery)).Status, await _h.PointerStatusAsync(delivery)));
    }

    [Fact]
    public async Task Q31b_stale_finalizer_lease_lost_under_the_lock_rolls_back()
    {
        var leases = new ScriptedLeases();
        await using var h = MessagingHarness.Create(db, leases: leases);
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var (_, delivery) = await h.ParentWithQueuedDeliveryAsync(ws);
        var pointer = await h.ClaimAsync(delivery);
        await h.SendWorkerAsync(new StartJobCommand(pointer));

        leases.LoseOnCall.Add(leases.Calls + 2); // authorizer passes, re-verification under the lock fails
        var outcome = await h.SendWorkerAsync(new FinalizeDeadJobCommand(pointer, JobErrorCodes.HandlerFailed));

        Assert.False(outcome.IsSuccess);
        Assert.Equal("running", (await h.JobStateAsync(delivery)).Status);
    }

    [Fact]
    public async Task Q33_terminal_dead_job_is_reconciled_by_the_exhausted_claim()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        await ExhaustAsync(delivery, started: true);
        await _h.AdminExecAsync("UPDATE messaging.jobs SET status = 'dead', last_error_code = 'handler_failed' WHERE id = $1", delivery);
        var before = await _h.JobStateAsync(delivery);

        var report = await _h.Orchestrator.RunOnceAsync(Ct);

        Assert.Equal(1, report.Reconciled);
        Assert.Equal("dead", await _h.PointerStatusAsync(delivery));
        Assert.Equal(before, await _h.JobStateAsync(delivery));
        Assert.Equal(0L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task Q24_exhausted_pointers_cannot_starve_eligible_work()
    {
        await using var h = MessagingHarness.Create(db, options: new JobRuntimeOptions { FinalizeBatch = 10 });
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var exhausted = new List<Guid>();
        for (var i = 0; i < 50; i++)
        {
            var job = Guid.CreateVersion7();
            await h.AdminExecAsync("INSERT INTO messaging.jobs (id, workspace_id, job_type, resource_id, idempotency_key, status, attempt_fence) VALUES ($1, $2, 'event.deliver', $1, $3, 'running', 8)",
                job, ws, "x-" + job.ToString("N"));
            await h.AdminExecAsync("""
                INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, status, available_at, lease_token, lease_until, attempt_count)
                VALUES ($1, $2, $3, 'running', now() - interval '1 hour', gen_random_uuid(), now() - interval '1 minute', 8)
                """, Guid.CreateVersion7(), ws, job);
            exhausted.Add(job);
        }

        var parent = (await h.CreateParentAsync(ws, "eligible", "k-eligible-00000001")).Value;
        var first = await h.Orchestrator.RunOnceAsync(Ct);

        Assert.Equal(10, first.DeadLettered);       // bounded finalization quota
        Assert.True(first.Succeeded >= 1);          // eligible work (publish, then its delivery) ran in the same cycle
        await h.DrainAsync(30);
        Assert.Equal(1L, await h.ChildrenOfAsync(parent));
        Assert.Equal(50L, await h.AdminScalarAsync("SELECT count(*) FROM messaging.jobs WHERE workspace_id = $1 AND status = 'dead' AND last_error_code = 'attempts_exhausted'", ws));
        Assert.Equal(0L, await h.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = $1 AND status IN ('queued', 'running')", ws));
    }

    // ---------- U16 / U17: worker transaction boundaries ----------

    [Fact]
    public async Task U16_start_and_complete_commit_in_separate_transactions_through_the_pipeline()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var pointer = await _h.ClaimAsync(delivery);
        await _h.SendWorkerAsync(new StartJobCommand(pointer));

        // StartJob is committed and visible to another session before CompleteJob begins.
        Assert.Equal(("running", 1), ((await _h.JobStateAsync(delivery)).Status, (await _h.JobStateAsync(delivery)).Fence));
        Assert.Equal(CompleteJobResult.Completed, (await _h.SendWorkerAsync(new CompleteJobCommand(pointer, JobCompletionKind.Succeeded))).Value.Result);
    }

    [Fact]
    public async Task U17_no_runtime_transaction_is_open_between_start_and_complete()
    {
        var app = "f04-u17-" + Guid.NewGuid().ToString("N")[..8];
        await using var h = MessagingHarness.Create(db, runtime: csb => csb.ApplicationName = app);
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var (_, delivery) = await h.ParentWithQueuedDeliveryAsync(ws);
        var pointer = await h.ClaimAsync(delivery);
        await h.SendWorkerAsync(new StartJobCommand(pointer));

        // This is where an external provider step would run (ADR-016 §5): no open tenant transaction exists.
        Assert.Equal(0L, await h.AdminScalarAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE application_name = $1 AND xact_start IS NOT NULL", app));
    }

    [Fact]
    public async Task Q26_non_system_actor_is_denied_job_commands()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var pointer = await _h.ClaimAsync(delivery);
        await using var scope = _h.Api.CreateAsyncScope(); // business actor, no job runtime registered
        var dispatcher = scope.ServiceProvider.GetRequiredService<BuildingBlocks.Application.Cqrs.IDispatcher>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(new StartJobCommand(pointer), Ct)); // no handler outside the worker
        var authorizer = new WorkerJobAuthorizer(_h.Queue);
        var decision = await authorizer.AuthorizeAsync(new StartJobCommand(pointer), new MemberActor("member"), Ct);
        Assert.False(decision.IsAllowed);
    }
}
