using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// The external provider step (ADR-016 §5, §8, Amendment A2; N01 design §4.5 and §10, PR 1 rows) on real PostgreSQL with the real
/// runtime and scheduler roles and a test-only module job. The central claim: a provider call starts only after its marker was
/// committed, and a possibly accepted call is never repeated.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class ExternalStepTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private ExternalJobKit _k = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ExternalStepTests));
        _k = await ExternalJobKit.CreateAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    // ---------- results table ----------

    [Fact]
    public async Task An_accepted_step_is_recorded_once_and_ends_job_and_pointer()
    {
        var (item, job) = await _k.ScheduleAsync();

        var step = await _k.RunEmailAsync();

        Assert.Equal((job, JobStepOutcome.Succeeded, ExternalStepResultKind.Accepted), (step!.JobId, step.Outcome, step.ProviderResult!.Kind));
        Assert.Equal("sent [1:sent]", await _k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(job));
        Assert.Null(await _k.RunEmailAsync());
        Assert.Equal((1, 1), (_k.Probe.Calls, _k.Probe.Records));
        _k.AssertNothingLeaked();
    }

    [Fact]
    public async Task A_definitely_refused_attempt_is_retried_and_the_last_one_ends_the_job()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.NotAccepted("smtp_4xx", providerAnswered: true));

        Assert.Equal(JobStepOutcome.Retried, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("queued [1:failed]", await _k.ItemAsync(item));
        Assert.Equal("failed/handler_failed pointer queued after 1", await _k.JobAsync(job));
        for (var attempt = 2; attempt <= 7; attempt++)
        {
            Assert.Equal(JobStepOutcome.Retried, (await _k.RunEmailAsync())!.Outcome);
        }

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("failed [1:failed, 2:failed, 3:failed, 4:failed, 5:failed, 6:failed, 7:failed, 8:failed]", await _k.ItemAsync(item));
        Assert.Equal("dead/attempts_exhausted pointer dead after 8", await _k.JobAsync(job));
        Assert.Equal(8, _k.Probe.Calls);
    }

    [Theory]
    [InlineData(false, "failed [1:failed]", "dead/provider_refused pointer dead after 1")]
    [InlineData(true, "unknown [1:unknown]", "dead/outcome_unknown pointer dead after 1")]
    public async Task A_final_refusal_and_an_unknown_outcome_end_the_job_at_once_with_attempts_left(bool unknown, string item, string job)
    {
        var scheduled = await _k.ScheduleAsync();
        _k.Probe.Provider = _ => Task.FromResult(unknown ? ExternalStepResult.Unknown : ExternalStepResult.Refused("recipient_rejected", providerAnswered: true));

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal(item, await _k.ItemAsync(scheduled.Item));
        Assert.Equal(job, await _k.JobAsync(scheduled.Job));
        Assert.Null(await _k.RunEmailAsync()); // never claimed again
        Assert.Equal(1, _k.Probe.Calls);
    }

    [Fact]
    public async Task A_result_can_ask_for_a_longer_delay_than_the_backoff()
    {
        var (_, job) = await _k.ScheduleAsync();
        _k.Probe.EndWith = ExternalStepResult.NotAccepted("key_unavailable", minimumRetryDelay: TimeSpan.FromHours(2));

        var step = await _k.RunEmailAsync();

        Assert.Equal((JobStepOutcome.Retried, (ExternalStepResult?)null), (step!.Outcome, step.ProviderResult));
        Assert.Equal(1L, await _k.H.AdminScalarAsync(
            "SELECT count(*) FROM messaging.dispatch_queue WHERE job_id = $1 AND available_at BETWEEN now() + interval '119 minutes' AND now() + interval '121 minutes'", job));
        Assert.Equal(0, _k.Probe.Calls);
    }

    // ---------- T4: the commit of the marker ----------

    /// <summary>T4: the session ends inside the held COMMIT, so the marker was not committed.</summary>
    [Fact]
    public async Task T4_a_prepare_whose_commit_failed_never_calls_the_provider_and_the_next_attempt_sends_once()
    {
        await _k.InstallCommitHoldAsync("INSERT");
        var (item, job) = await _k.ScheduleAsync();

        var running = await _k.DuringCommitAsync(() => _k.RunEmailAsync(), async admin =>
        {
            await using var kill = new NpgsqlCommand("""
                SELECT count(pg_terminate_backend(a.pid)) FROM pg_stat_activity a
                WHERE a.query = 'COMMIT' AND a.wait_event_type = 'Lock' AND a.datname = current_database()
                """, admin);
            Assert.Equal(1L, (long)(await kill.ExecuteScalarAsync(Ct))!);
        });
        var step = await running;

        Assert.Equal((JobStepOutcome.Retried, 0), (step!.Outcome, _k.Probe.Calls));
        Assert.Equal("queued", await _k.ItemAsync(item)); // no marker
        Assert.Single(_k.Logs.Of(46002));

        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent [2:sent]", await _k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 2", await _k.JobAsync(job));
        Assert.Equal(1, _k.Probe.Calls);
    }

    /// <summary>
    /// T4: the client loses its connection while the server is still inside the COMMIT. The recording waits for the same job row
    /// lock, so the lost commit is decided when it reads: the marker is there, and only this attempt's own marker is closed.
    /// </summary>
    [Fact]
    public async Task T4_a_lost_answer_to_an_applied_marker_commit_closes_that_marker_and_the_next_attempt_sends_once()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await ExternalJobKit.CreateAsync(db, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        await k.InstallCommitHoldAsync("INSERT");
        var (item, job) = await k.ScheduleAsync();

        var running = await k.DuringCommitAsync(() => k.RunEmailAsync(), async _ =>
        {
            relay.ResetAll(); // the client's side fails; the backend is still waiting inside COMMIT
            await k.UntilAsync("""
                SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_app' AND state = 'active'
                  AND wait_event_type = 'Lock' AND query ILIKE '%messaging.jobs%FOR UPDATE%'
                """, "the recording waiting for the job row lock of the lost commit");
            Assert.Equal((0, 0), (k.Probe.Calls, k.Probe.Records));
        });
        var step = await running;

        Assert.Equal((JobStepOutcome.Retried, 0), (step!.Outcome, k.Probe.Calls));
        Assert.Equal("queued [1:failed]", await k.ItemAsync(item)); // the committed marker, closed as definitely not sent

        Assert.Equal(JobStepOutcome.Succeeded, (await k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent [1:failed, 2:sent]", await k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 2", await k.JobAsync(job));
        Assert.Equal(1, k.Probe.Calls);
    }

    [Fact]
    public async Task A_prepare_that_throws_after_its_writes_leaves_no_marker_and_is_retried()
    {
        var (item, _) = await _k.ScheduleAsync();
        _k.Probe.AfterMarker = static () => throw new InvalidOperationException($"failed for {ExternalProbe.Secret}");

        Assert.Equal(JobStepOutcome.Retried, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal(("queued", 0), (await _k.ItemAsync(item), _k.Probe.Calls));

        _k.Probe.AfterMarker = null;
        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal(("sent [2:sent]", 1), (await _k.ItemAsync(item), _k.Probe.Calls));
        _k.AssertNothingLeaked(); // the exception text is not logged
    }

    // ---------- T7: one claim, repeated commands ----------

    [Fact]
    public async Task T7_repeating_start_and_prepare_with_one_claim_gives_no_second_input()
    {
        var (item, _) = await _k.ScheduleAsync();
        var pointer = await _k.ClaimEmailAsync();

        Assert.Equal(StartJobResult.Started, (await _k.H.SendWorkerAsync(new StartJobCommand(pointer))).Value.Result);
        var first = (await _k.H.SendWorkerAsync(new PrepareExternalStepCommand(pointer))).Value;
        Assert.Equal(StartJobResult.AlreadyStarted, (await _k.H.SendWorkerAsync(new StartJobCommand(pointer))).Value.Result);
        var second = (await _k.H.SendWorkerAsync(new PrepareExternalStepCommand(pointer))).Value;

        Assert.Equal(PrepareExternalStepStatus.Ready, first.Status);
        Assert.Equal((PrepareExternalStepStatus.Ended, ExternalStepResultKind.Unknown), (second.Status, second.Result!.Kind));
        Assert.Null(second.Input);
        Assert.Equal("sending [1:sending]", await _k.ItemAsync(item));
        Assert.DoesNotContain(ExternalProbe.Secret, first.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ExternalProbe.Secret, new { first.Input }.ToString()!, StringComparison.Ordinal);
    }

    // ---------- T11: the executor ----------

    [Fact]
    public async Task T11_an_executor_that_throws_has_an_unknown_outcome()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.Provider = static _ => throw new InvalidOperationException($"550 rejected {ExternalProbe.Secret}");

        var step = await _k.RunEmailAsync();

        Assert.Equal((JobStepOutcome.Dead, ExternalStepResultKind.Unknown), (step!.Outcome, step.ProviderResult!.Kind));
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await _k.JobAsync(job));
        Assert.Equal("InvalidOperationException", Assert.Single(_k.Logs.Of(46003)).Fields["ErrorType"]);
        _k.AssertNothingLeaked();
    }

    [Fact]
    public async Task T11_a_result_is_kept_when_disposing_the_executors_scope_fails()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.ThrowOnExecutorDispose = true;

        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("sent [1:sent]", await _k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(job));
        await UntilAsync(() => _k.Logs.Of(46003).Any()); // disposal runs beside the recording; its exception text must not be logged
        _k.AssertNothingLeaked();
    }

    [Fact]
    public async Task T11_a_result_is_neither_changed_nor_delayed_by_a_scope_that_never_finishes_disposing()
    {
        await using var k = await ExternalJobKit.CreateAsync(db, options: new JobRuntimeOptions { ExecutionGrace = TimeSpan.FromMilliseconds(300) });
        var never = new TaskCompletionSource();
        k.Probe.OnExecutorDispose = () => never.Task;
        var accepted = await k.ScheduleAsync();
        Assert.Equal(JobStepOutcome.Succeeded, (await k.RunEmailAsync().WaitAsync(TimeSpan.FromSeconds(15), Ct))!.Outcome);
        Assert.Equal("sent [1:sent]", await k.ItemAsync(accepted.Item));
        await UntilAsync(() => k.Logs.Of(46011).Any()); // the stuck scope is not silent

        // The same for a call that failed: its answer does not wait for the disposal either, so it is not reported as overdue.
        k.Probe.Provider = static _ => throw new InvalidOperationException("the connection broke");
        var failed = await k.ScheduleAsync();
        Assert.Equal(JobStepOutcome.Dead, (await k.RunEmailAsync().WaitAsync(TimeSpan.FromSeconds(15), Ct))!.Outcome);
        Assert.Equal("unknown [1:unknown]", await k.ItemAsync(failed.Item));
        Assert.Empty(k.Logs.Of(46007));
        never.SetResult();
    }

    [Fact]
    public async Task T11_an_executor_that_cannot_be_created_never_called_the_provider_and_the_attempt_is_retried()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.ThrowOnExecutorCreate = true;

        var step = await _k.RunEmailAsync();

        Assert.Equal((JobStepOutcome.Retried, true), (step!.Outcome, step.ProviderResult!.ProviderUnavailable)); // the lane pauses
        Assert.Single(_k.Logs.Of(46010));
        Assert.Empty(_k.Logs.Of(46003)); // no call was made, so nothing is said about its outcome
        Assert.Equal(("queued [1:failed]", 0), (await _k.ItemAsync(item), _k.Probe.Calls));
        Assert.Equal("failed/handler_failed pointer queued after 1", await _k.JobAsync(job));
        _k.AssertNothingLeaked();
    }

    /// <summary>The step's own time limit: a call that honours it, and one that ignores it. Neither holds the lane, and both are unknown.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T27_a_call_beyond_its_time_limit_is_unknown_and_does_not_hold_the_lane(bool honoursItsToken)
    {
        // A long grace for the call that ends by its own limit, so a slow machine cannot make it look overdue; a short one for the other.
        await using var k = await ExternalJobKit.CreateAsync(db, options: new JobRuntimeOptions { ExecutionGrace = honoursItsToken ? TimeSpan.FromSeconds(15) : TimeSpan.FromMilliseconds(300) });
        var (item, job) = await k.ScheduleAsync(ProbeJobs.SendBriefly);
        var release = new TaskCompletionSource<ExternalStepResult>();
        k.Probe.Provider = ct => honoursItsToken ? release.Task.WaitAsync(ct) : release.Task;

        var step = await k.RunEmailAsync().WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal((JobStepOutcome.Dead, ExternalStepResultKind.Unknown), (step!.Outcome, step.ProviderResult!.Kind));
        Assert.Equal("unknown [1:unknown]", await k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await k.JobAsync(job));
        Assert.Equal(honoursItsToken ? 0 : 1, k.Logs.Of(46007).Count(e => e.Level == LogLevel.Error));

        release.SetResult(ExternalStepResult.Accepted); // far too late
        if (!honoursItsToken)
        {
            await UntilAsync(() => k.Logs.Of(46008).Any());
        }

        Assert.Equal("unknown [1:unknown]", await k.ItemAsync(item));
        Assert.Equal(1, k.Probe.Calls);
    }

    // ---------- T12: recording ----------

    /// <summary>Owner clarification and INV-1, enforced by the runtime itself: whatever a module's recording returns, a possibly
    /// accepted step never goes back to the queue.</summary>
    [Theory]
    [InlineData(ExternalStepResultKind.Unknown)]
    [InlineData(ExternalStepResultKind.Accepted)]
    public async Task A_recording_that_would_requeue_a_possibly_accepted_step_is_refused_and_nothing_is_sent_again(ExternalStepResultKind kind)
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.Provider = _ => Task.FromResult(kind == ExternalStepResultKind.Accepted ? ExternalStepResult.Accepted : ExternalStepResult.Unknown);
        _k.Probe.RecordAs = ExternalStepResult.NotAccepted("wrong_module_code");

        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sending [1:sending]", await _k.ItemAsync(item)); // rolled back: the marker stays open
        Assert.Equal("running/- pointer running after 1", await _k.JobAsync(job));

        _k.Probe.RecordAs = null;
        await _k.ExpireLeasesAsync();
        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal(1, _k.Probe.Calls);
    }

    /// <summary>The recording committed, only the queue update failed: the queue update alone is repeated, so the requested delay holds.</summary>
    [Fact]
    public async Task T12_a_failed_queue_update_after_the_recording_is_repeated_alone_and_keeps_the_delay()
    {
        var options = new JobRuntimeOptions();
        await using var k = await ExternalJobKit.CreateAsync(db, options: options);
        options.RecordingRetryDelays = new HookedDelays(2, () => k.H.AdminExecAsync("GRANT UPDATE (available_at) ON messaging.dispatch_queue TO docrelay_scheduler").GetAwaiter().GetResult());
        var (item, job) = await k.ScheduleAsync();
        k.Probe.EndWith = ExternalStepResult.NotAccepted("key_unavailable", minimumRetryDelay: TimeSpan.FromHours(2));
        k.Probe.OnRecord = _ => k.H.AdminExecAsync("REVOKE UPDATE (available_at) ON messaging.dispatch_queue FROM docrelay_scheduler").GetAwaiter().GetResult();

        Assert.Equal(JobStepOutcome.Retried, (await k.RunEmailAsync())!.Outcome);

        Assert.Equal(("queued", 1), (await k.ItemAsync(item), k.Probe.Records));
        Assert.Equal(1L, await k.H.AdminScalarAsync(
            "SELECT count(*) FROM messaging.dispatch_queue WHERE job_id = $1 AND status = 'queued' AND available_at > now() + interval '119 minutes'", job));
    }

    /// <summary>The waits between recording tries; reading one runs the hook, exactly between two tries.</summary>
    private sealed class HookedDelays(int count, Action onRead) : IReadOnlyList<TimeSpan>
    {
        public int Count => count;

        public TimeSpan this[int index]
        {
            get
            {
                onRead();
                return TimeSpan.Zero;
            }
        }

        public IEnumerator<TimeSpan> GetEnumerator() => Enumerable.Repeat(TimeSpan.Zero, count).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task T12_a_recording_that_fails_is_repeated_without_repeating_the_step()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.OnRecord = static n =>
        {
            if (n <= 2)
            {
                throw new InvalidOperationException("the database is away");
            }
        };

        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal((1, 3), (_k.Probe.Calls, _k.Probe.Records));
        Assert.Equal("sent [1:sent]", await _k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(job));
    }

    [Fact]
    public async Task T12_a_result_that_can_never_be_recorded_becomes_unknown_at_the_next_claim_and_is_not_sent_again()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.OnRecord = static _ => throw new InvalidOperationException("the database is away");

        var step = await _k.RunEmailAsync();

        Assert.Equal((JobStepOutcome.Abandoned, ExternalStepResultKind.Accepted), (step!.Outcome, step.ProviderResult!.Kind));
        Assert.Equal("Accepted", Assert.Single(_k.Logs.Of(46004)).Fields["Result"]);
        Assert.Equal("sending [1:sending]", await _k.ItemAsync(item));

        _k.Probe.OnRecord = null;
        Assert.Null(await _k.RunEmailAsync()); // its lease is still live
        await _k.ExpireLeasesAsync();
        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 2", await _k.JobAsync(job));
        Assert.Equal(1, _k.Probe.Calls);
    }

    /// <summary>T12: the recording's COMMIT is applied, but its answer is lost, for each kind of result.</summary>
    [Theory]
    [InlineData(ExternalStepResultKind.Accepted, "sent [1:sent]", "succeeded/- pointer succeeded after 1", 1)]
    [InlineData(ExternalStepResultKind.Refused, "failed [1:failed]", "dead/provider_refused pointer dead after 1", 1)]
    [InlineData(ExternalStepResultKind.Unknown, "unknown [1:unknown]", "dead/outcome_unknown pointer dead after 1", 1)]
    [InlineData(ExternalStepResultKind.NotAccepted, "sent [1:failed, 2:sent]", "succeeded/- pointer succeeded after 2", 2)]
    public async Task T12_a_recording_whose_answer_was_lost_is_repeated_harmlessly(ExternalStepResultKind kind, string finalItem, string finalJob, int calls)
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await ExternalJobKit.CreateAsync(db, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        await k.InstallCommitHoldAsync("UPDATE");
        var (item, job) = await k.ScheduleAsync();
        k.Probe.Provider = _ => Task.FromResult(kind switch
        {
            ExternalStepResultKind.Accepted => ExternalStepResult.Accepted,
            ExternalStepResultKind.Refused => ExternalStepResult.Refused("message_rejected", providerAnswered: true),
            ExternalStepResultKind.NotAccepted => ExternalStepResult.NotAccepted("smtp_4xx", providerAnswered: true),
            _ => ExternalStepResult.Unknown,
        });

        var running = await k.DuringCommitAsync(() => k.RunEmailAsync(), _ =>
        {
            relay.ResetAll();
            return Task.CompletedTask;
        });
        var step = await running;

        // A final result is found final and only reconciled. A scheduled retry is found superseded: the pointer waits for its lease.
        Assert.Equal(kind == ExternalStepResultKind.NotAccepted ? JobStepOutcome.Abandoned : JobStepOutcome.Reconciled, step!.Outcome);
        Assert.Equal((1, 1), (k.Probe.Calls, k.Probe.Records)); // the repeat never reaches the module's recording
        k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.Accepted);
        await k.ExpireLeasesAsync();
        await k.RunEmailAsync();

        Assert.Equal(finalItem, await k.ItemAsync(item));
        Assert.Equal(finalJob, await k.JobAsync(job));
        Assert.Equal(calls, k.Probe.Calls);
    }

    // ---------- T5 and T6, runtime part: a late result ----------

    [Fact]
    public async Task T6_a_late_result_after_finalization_of_the_last_attempt_is_dropped()
    {
        var (item, job) = await _k.ScheduleAsync(ProbeJobs.SendOnce);
        var release = new TaskCompletionSource();
        _k.Probe.Provider = async _ =>
        {
            await release.Task;
            return ExternalStepResult.Accepted;
        };

        var sending = _k.RunEmailAsync();
        await _k.UntilAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", "the marker", item);
        await _k.ExpireLeasesAsync();
        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).DeadLettered); // the default lane finalizes every lane
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await _k.JobAsync(job));

        release.SetResult();
        Assert.Equal(JobStepOutcome.Abandoned, (await sending)!.Outcome);

        AssertDroppedAcceptance();
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await _k.JobAsync(job));
        Assert.Equal(1, _k.Probe.Calls);
    }

    [Fact]
    public async Task T5_a_worker_that_lost_its_lease_during_the_step_changes_nothing()
    {
        var (item, job) = await _k.ScheduleAsync();
        var release = new TaskCompletionSource();
        _k.Probe.Provider = async _ =>
        {
            await release.Task;
            return ExternalStepResult.Accepted;
        };

        var sending = _k.RunEmailAsync();
        await _k.UntilAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", "the marker", item);
        await _k.ExpireLeasesAsync();
        // The second claim finds the open marker. Bounded: a runtime that sent again would wait for the same release.
        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync().WaitAsync(TimeSpan.FromSeconds(15), Ct))!.Outcome);
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));

        release.SetResult();
        Assert.Equal(JobStepOutcome.Abandoned, (await sending)!.Outcome);
        AssertDroppedAcceptance();
        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 2", await _k.JobAsync(job));
        Assert.Equal(1, _k.Probe.Calls);
    }

    /// <summary>With the lease gone the recording is refused at authorization: the acceptance that could not be recorded is an Error event.</summary>
    private void AssertDroppedAcceptance()
    {
        var dropped = Assert.Single(_k.Logs.Of(46004));
        Assert.Equal(("Accepted", BuildingBlocks.Application.Results.ErrorCodes.NotFound, LogLevel.Error), (dropped.Fields["Result"], dropped.Fields["Failure"], dropped.Level));
    }

    // ---------- T14 (ADR-016 Q27) ----------

    [Fact]
    public async Task T14_Q27_the_provider_call_runs_with_no_open_runtime_transaction_and_no_job_lock()
    {
        var app = "n01-t14-" + Guid.NewGuid().ToString("N")[..8];
        await using var k = await ExternalJobKit.CreateAsync(db, runtime: csb => csb.ApplicationName = app);
        var (_, job) = await k.ScheduleAsync();
        long? open = null, locked = null;
        k.Probe.Provider = async _ =>
        {
            open = await k.H.AdminScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE application_name = $1 AND xact_start IS NOT NULL", app);
            // NOWAIT would fail with 55P03 if the job row were locked.
            locked = await k.H.AdminScalarAsync("SELECT count(*) FROM (SELECT id FROM messaging.jobs WHERE id = $1 FOR UPDATE NOWAIT) j", job);
            return ExternalStepResult.Accepted;
        };

        Assert.Equal(JobStepOutcome.Succeeded, (await k.RunEmailAsync())!.Outcome);
        Assert.Equal((0L, 1L), (open!.Value, locked!.Value));
    }

    // ---------- T27: shutdown ----------

    [Fact]
    public async Task T27_a_stop_before_prepare_writes_no_marker_and_a_later_claim_sends()
    {
        var (item, _) = await _k.ScheduleAsync();
        using var stop = new CancellationTokenSource();
        var worker = _k.H.Worker;
        // The first command scope is StartJob's: stop the host the moment it is disposed, before Prepare.
        var orchestrator = new JobOrchestrator(new StopAfterFirstScope(worker.GetRequiredService<IServiceScopeFactory>(), stop), _k.H.Queue,
            worker.GetRequiredService<RetryBackoffOptions>(), worker.GetRequiredService<JobRuntimeOptions>(), worker.GetRequiredService<JobTypeRegistry>(), TimeProvider.System);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.RunNextAsync(JobLane.Email, stop.Token));
        Assert.Equal(("queued", 0), (await _k.ItemAsync(item), _k.Probe.Calls));

        await _k.ExpireLeasesAsync();
        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal(("sent [2:sent]", 1), (await _k.ItemAsync(item), _k.Probe.Calls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T27_a_stop_after_the_marker_or_during_the_step_still_sends_and_records(bool duringStep)
    {
        var (item, job) = await _k.ScheduleAsync();
        using var stop = new CancellationTokenSource();
        var tokenOfStep = CancellationToken.None;
        if (!duringStep)
        {
            _k.Probe.AfterMarker = stop.Cancel;
        }

        _k.Probe.Provider = async ct =>
        {
            if (duringStep)
            {
                await stop.CancelAsync();
            }

            tokenOfStep = ct;
            await Task.Yield();
            return ct.IsCancellationRequested ? ExternalStepResult.Unknown : ExternalStepResult.Accepted;
        };

        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync(stop.Token))!.Outcome);

        Assert.True(stop.IsCancellationRequested);
        Assert.True(tokenOfStep.CanBeCanceled); // the step's own budget, not the host's token
        Assert.Equal("sent [1:sent]", await _k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(job));
    }

    private sealed class StopAfterFirstScope(IServiceScopeFactory inner, CancellationTokenSource stop) : IServiceScopeFactory
    {
        private int _scopes;

        public IServiceScope CreateScope() => new Scope(inner.CreateAsyncScope(), Interlocked.Increment(ref _scopes) == 1 ? stop : null);

        private sealed class Scope(AsyncServiceScope inner, CancellationTokenSource? stop) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;

            public void Dispose() => throw new NotSupportedException();

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                await (stop?.CancelAsync() ?? Task.CompletedTask);
            }
        }
    }

    // ---------- T29: the heartbeat ----------

    [Fact]
    public async Task T29_failing_lease_renewals_neither_replace_the_result_nor_end_the_cycle()
    {
        await using var k = await ExternalJobKit.CreateAsync(db, options: new JobRuntimeOptions { Lease = TimeSpan.FromSeconds(3) });
        var first = await k.ScheduleAsync();
        var second = await k.ScheduleAsync();
        k.Probe.Provider = async _ =>
        {
            if (k.Probe.Calls > 1)
            {
                return ExternalStepResult.Accepted;
            }

            await k.H.AdminExecAsync("REVOKE UPDATE (lease_until) ON messaging.dispatch_queue FROM docrelay_scheduler");
            try
            {
                await UntilAsync(() => k.Logs.Of(46006).Count() >= 2);
            }
            finally
            {
                await k.H.AdminExecAsync("GRANT UPDATE (lease_until) ON messaging.dispatch_queue TO docrelay_scheduler");
            }

            await k.UntilAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE job_id = $1 AND lease_until > now() + interval '2 seconds'",
                "a renewal after the failures", first.Job);
            return ExternalStepResult.Accepted;
        };

        var report = await k.Runner.RunCycleAsync(Ct);

        Assert.Equal(2, report.Claimed);
        Assert.Equal("sent [1:sent]", await k.ItemAsync(first.Item));
        Assert.Equal("sent [1:sent]", await k.ItemAsync(second.Item));
        Assert.Equal(2, k.Probe.Calls);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition was never met");
            await Task.Delay(20, Ct);
        }
    }

    // ---------- the lease under Prepare's lock ----------

    [Fact]
    public async Task A_lease_lost_while_the_marker_is_written_rolls_it_back_and_the_provider_is_not_called()
    {
        var leases = new ScriptedLeases();
        await using var k = await ExternalJobKit.CreateAsync(db, leases: leases);
        var (item, job) = await k.ScheduleAsync();
        // Start: authorizer, then under the lock. Prepare: authorizer, then under the lock, after the marker was written.
        leases.LoseOnCall.Add(leases.Calls + 4);
        var markers = 0;
        k.Probe.AfterMarker = () => markers++;

        Assert.Equal(JobStepOutcome.Abandoned, (await k.RunEmailAsync())!.Outcome);

        Assert.Equal((1, 0, 0), (markers, k.Probe.Calls, k.Probe.Records));
        Assert.Equal("queued", await k.ItemAsync(item));
        await k.ExpireLeasesAsync();
        Assert.Equal(JobStepOutcome.Succeeded, (await k.RunEmailAsync())!.Outcome); // a definite state, not an unknown one
        Assert.Equal("succeeded/- pointer succeeded after 2", await k.JobAsync(job));
    }

    // ---------- T34: authorization ----------

    [Fact]
    public async Task T34_prepare_is_denied_to_another_actor_and_with_a_stale_lease()
    {
        var (item, _) = await _k.ScheduleAsync();
        var stale = await _k.ClaimEmailAsync();
        await _k.H.SendWorkerAsync(new StartJobCommand(stale));

        var decision = await new WorkerJobAuthorizer(_k.H.Queue).AuthorizeAsync(new PrepareExternalStepCommand(stale), new MemberActor("member"), Ct);
        Assert.False(decision.IsAllowed);
        await using (var api = _k.H.Api.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                api.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new PrepareExternalStepCommand(stale), Ct)); // no handler outside the Worker
        }

        await _k.ExpireLeasesAsync();
        Assert.Equal(stale.PointerId, (await _k.ClaimEmailAsync()).PointerId); // a newer claim replaced the token
        Assert.False((await _k.H.SendWorkerAsync(new PrepareExternalStepCommand(stale))).IsSuccess);
        Assert.Equal(("queued", 0), (await _k.ItemAsync(item), _k.Probe.Calls));
    }

    // ---------- T41 ----------

    [Fact]
    public async Task T41_the_effective_result_decides_the_job_and_the_queue_not_the_one_passed_in()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.NotAccepted("smtp_4xx", providerAnswered: true));
        _k.Probe.RecordAs = ExternalStepResult.Unknown;

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await _k.JobAsync(job));
        Assert.Null(await _k.RunEmailAsync());
        Assert.Equal(1, _k.Probe.Calls);
    }

    [Fact]
    public async Task An_accepted_result_that_the_module_records_differently_is_logged()
    {
        await _k.ScheduleAsync();
        _k.Probe.RecordAs = ExternalStepResult.Unknown;

        await _k.RunEmailAsync();

        Assert.Equal(LogLevel.Warning, Assert.Single(_k.Logs.Of(46005)).Level);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T41_a_dead_result_whose_pointer_update_was_lost_is_only_reconciled(bool lastAttempt)
    {
        var (item, job) = await _k.ScheduleAsync(lastAttempt ? ProbeJobs.SendOnce : ProbeJobs.Send);
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.Refused("message_rejected", providerAnswered: true));
        _k.H.Orchestrator.SkipQueueCompletion = static _ => true;
        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("dead/provider_refused pointer running after 1", await _k.JobAsync(job));
        _k.H.Orchestrator.SkipQueueCompletion = null;
        await _k.ExpireLeasesAsync();

        if (lastAttempt)
        {
            Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).Reconciled); // the exhausted claim
        }
        else
        {
            Assert.Equal(JobStepOutcome.Reconciled, (await _k.RunEmailAsync())!.Outcome);
        }

        Assert.Equal("failed [1:failed]", await _k.ItemAsync(item));
        Assert.Equal($"dead/provider_refused pointer dead after {(lastAttempt ? 1 : 2)}", await _k.JobAsync(job));
        Assert.Equal((1, 1), (_k.Probe.Calls, _k.Probe.Records));
    }

    // ---------- jobs that cannot run ----------

    [Fact]
    public async Task A_job_that_names_another_tenants_item_ends_as_scope_mismatch_and_touches_nothing()
    {
        var other = Guid.CreateVersion7();
        await _k.H.SeedWorkspaceAsync(other);
        var foreign = Guid.CreateVersion7();
        await _k.InWorkspaceAsync(async (services, ct) =>
        {
            await _k.AddItemAsync(services, foreign, ct);
            return TransactionOutcome.Commit(true);
        }, other);
        var job = await _k.InWorkspaceAsync(async (services, ct) =>
            TransactionOutcome.Commit(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(ProbeJobs.Send, foreign, null, ct)));

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("dead/scope_mismatch pointer dead after 1", await _k.JobAsync(job));
        Assert.Equal(("queued", 0), (await _k.ItemAsync(foreign), _k.Probe.Calls));
    }

    [Fact]
    public async Task An_external_job_in_the_default_lane_is_refused_and_never_sent()
    {
        var (item, job) = await _k.ScheduleAsync();
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET lane = 'default' WHERE job_id = $1", job);

        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).DeadLettered);

        Assert.Equal("dead/scope_mismatch pointer dead after 1", await _k.JobAsync(job));
        Assert.Equal(("failed", 0), (await _k.ItemAsync(item), _k.Probe.Calls));
    }

    /// <summary>The module closed its row earlier for its own reason (as the expiry job will): the exhausted job carries that reason.</summary>
    [Fact]
    public async Task An_exhausted_job_takes_the_definite_reason_the_module_already_stored()
    {
        var (_, job) = await _k.ScheduleAsync(ProbeJobs.SendOnce);
        await _k.ClaimEmailAsync();
        await _k.ExpireLeasesAsync();
        _k.Probe.RecordAs = ExternalStepResult.Refused("expired", JobErrorCodes.Expired);

        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).DeadLettered);

        Assert.Equal("dead/expired pointer dead after 1", await _k.JobAsync(job));
    }

    [Fact]
    public async Task A_finalization_that_fails_is_logged_as_an_error_and_succeeds_later()
    {
        var (item, job) = await _k.ScheduleAsync(ProbeJobs.SendOnce);
        await _k.ClaimEmailAsync(); // the only attempt is used without StartJob
        await _k.ExpireLeasesAsync();
        _k.Probe.OnRecord = static _ => throw new InvalidOperationException($"failed for {ExternalProbe.Secret}");

        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).Abandoned);
        Assert.Equal(LogLevel.Error, Assert.Single(_k.Logs.Of(46001)).Level);

        _k.Probe.OnRecord = null;
        await _k.ExpireLeasesAsync();
        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).DeadLettered);
        Assert.Equal("failed", await _k.ItemAsync(item));
        Assert.Equal("dead/attempts_exhausted pointer dead after 1", await _k.JobAsync(job));
        _k.AssertNothingLeaked();
    }
}
