using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// N01-R1 (owner review of PR 1): a result's minimum retry delay (design §4.5, F13, OD-N01-8: a missing key is retried two hours later or
/// more) survives a lost commit answer, failing queue updates and a Worker that ends between the two. Once the result is recorded, no
/// Worker claims the job before the delay is over, so no attempt is used early. Real PostgreSQL and real roles; time passes by moving
/// the pointer's own times back, never by waiting.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class MinimumRetryDelayTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan TwoHours = TimeSpan.FromHours(2);
    private static readonly ExternalStepResult KeyMissing = ExternalStepResult.NotAccepted("key_unavailable", minimumRetryDelay: TwoHours);

    private IsolatedDatabase db = null!;
    private ExternalJobKit _k = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(MinimumRetryDelayTests));
        _k = await ExternalJobKit.CreateAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    /// <summary>
    /// Another Worker process on the same database. It claims nothing after the ordinary lease, nothing a minute before the two hours are
    /// over, and exactly the next attempt afterwards.
    /// </summary>
    private async Task AssertNextAttemptOnlyAfterTheDelayAsync(ExternalJobKit k, Guid item, Guid job, string recorded)
    {
        await using var other = await ExternalJobKit.CreateAsync(db);

        await k.ElapseAsync(job, TimeSpan.FromMinutes(3)); // longer than the ordinary two-minute lease
        Assert.Null(await other.RunEmailAsync());
        Assert.Equal(0, (await other.H.Orchestrator.RunOnceAsync(Ct)).Claimed); // nor by the default loop
        await k.ElapseAsync(job, TimeSpan.FromMinutes(116));
        Assert.Null(await other.RunEmailAsync());
        Assert.Equal($"{recorded} after 1", await k.JobAsync(job)); // no attempt was used, and the job was not touched

        await k.ElapseAsync(job, TimeSpan.FromMinutes(2));
        Assert.Equal(JobStepOutcome.Succeeded, (await other.RunEmailAsync())!.Outcome);
        Assert.Equal("sent [2:sent]", await k.ItemAsync(item));
        Assert.Equal("succeeded/- pointer succeeded after 2", await k.JobAsync(job));
        Assert.Equal((0, 1), (k.Probe.Calls, other.Probe.Calls));
    }

    [Fact]
    public async Task R1_a_the_delay_survives_a_recording_whose_commit_answer_was_lost()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await ExternalJobKit.CreateAsync(db, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        await k.InstallCommitHoldAsync("UPDATE", "parents"); // the recording updates the item
        var (item, job) = await k.ScheduleAsync();
        k.Probe.EndWith = KeyMissing;

        var running = await k.DuringCommitAsync(() => k.RunEmailAsync(), _ =>
        {
            relay.ResetAll();
            return Task.CompletedTask;
        });
        Assert.Equal(JobStepOutcome.Abandoned, (await running)!.Outcome); // the repeat finds its own recording and leaves the pointer

        Assert.Equal(1, k.Probe.Records);
        await AssertNextAttemptOnlyAfterTheDelayAsync(k, item, job, "failed/handler_failed pointer running");
    }

    [Fact]
    public async Task R1_b_the_delay_survives_when_every_queue_update_after_the_recording_fails()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.EndWith = KeyMissing;
        _k.Probe.OnRecord = _ => Revoke("available_at");

        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        Assert.Single(_k.Logs.Of(46009));
        await GrantAsync("available_at");

        await AssertNextAttemptOnlyAfterTheDelayAsync(_k, item, job, "failed/handler_failed pointer running");
    }

    /// <summary>The Worker ends after it held the pointer and before the recording committed: the bound holds, nothing is recorded, and
    /// the next attempt starts clean.</summary>
    [Fact]
    public async Task R1_c_the_delay_survives_a_worker_that_ends_before_the_recording_commits()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.EndWith = KeyMissing;
        _k.Probe.OnRecord = static _ => throw new InvalidOperationException("the Worker ends here");

        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);

        await AssertNextAttemptOnlyAfterTheDelayAsync(_k, item, job, "running/- pointer running");
    }

    /// <summary>The order is the guarantee: a delay that cannot be held is not recorded either. A known limit: a Worker or scheduler
    /// connection that fails before the hold is confirmed costs one early attempt each time (see also R1_h).</summary>
    [Fact]
    public async Task R1_d_a_delay_that_cannot_be_held_is_not_recorded_and_the_job_is_claimed_after_its_ordinary_lease()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.EndWith = KeyMissing;
        _k.Probe.OnPrepare = () => Revoke("lease_until"); // after the claim, before the hold

        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal(0, _k.Probe.Records);
        Assert.Equal("running/- pointer running after 1", await _k.JobAsync(job));
        Assert.Single(_k.Logs.Of(46004));
        await GrantAsync("lease_until");
        (_k.Probe.OnPrepare, _k.Probe.EndWith) = (null, null);
        Assert.Null(await _k.RunEmailAsync());
        await _k.ElapseAsync(job, TimeSpan.FromMinutes(3));
        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent [2:sent]", await _k.ItemAsync(item));
    }

    /// <summary>A heartbeat during a slow recording renews the hold; it never puts the ordinary lease back.</summary>
    [Fact]
    public async Task R1_e_a_heartbeat_during_the_recording_does_not_shorten_the_hold()
    {
        await using var k = await ExternalJobKit.CreateAsync(db, options: new JobRuntimeOptions { Lease = TimeSpan.FromSeconds(3) });
        var (_, job) = await k.ScheduleAsync();
        k.Probe.EndWith = KeyMissing;
        const string leaseEpochMilliseconds = "SELECT (extract(epoch FROM lease_until) * 1000)::bigint FROM messaging.dispatch_queue WHERE job_id = $1";
        long renewed = 0, minutesLeft = 0;
        k.Probe.OnRecord = _ =>
        {
            var held = k.H.AdminScalarAsync(leaseEpochMilliseconds, job).GetAwaiter().GetResult();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((renewed = k.H.AdminScalarAsync(leaseEpochMilliseconds, job).GetAwaiter().GetResult()) == held && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20); // until a heartbeat wrote the lease again (observed, bounded); the hook runs inside the recording
            }

            minutesLeft = k.H.AdminScalarAsync("SELECT (extract(epoch FROM lease_until - now()) / 60)::bigint FROM messaging.dispatch_queue WHERE job_id = $1", job).GetAwaiter().GetResult();
            Assert.NotEqual(held, renewed);
        };

        Assert.Equal(JobStepOutcome.Retried, (await k.RunEmailAsync())!.Outcome);
        Assert.InRange(minutesLeft, 119, 121);
    }

    /// <summary>A recording cannot add a delay that was never held.</summary>
    [Fact]
    public async Task R1_f_a_recording_cannot_ask_for_a_longer_delay_than_its_result()
    {
        var added = await _k.ScheduleAsync();
        _k.Probe.EndWith = ExternalStepResult.NotAccepted("without_a_delay");
        _k.Probe.RecordAs = KeyMissing;
        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("running/- pointer running after 1", await _k.JobAsync(added.Job)); // refused and rolled back
    }

    /// <summary>INV-1 under a hold: a provider call with a delayed result whose recording never commits leaves its marker open. The hold only
    /// postpones the next claim, which finds the marker and sends nothing.</summary>
    [Fact]
    public async Task R1_g_a_held_job_with_an_open_marker_is_never_sent_again()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.NotAccepted("try_later", providerAnswered: true, minimumRetryDelay: TwoHours));
        _k.Probe.OnRecord = static _ => throw new InvalidOperationException("the Worker ends here");
        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sending [1:sending]", await _k.ItemAsync(item));
        _k.Probe.OnRecord = null;

        await _k.ElapseAsync(job, TimeSpan.FromMinutes(3));
        Assert.Null(await _k.RunEmailAsync());
        await _k.ElapseAsync(job, TimeSpan.FromMinutes(116));
        Assert.Null(await _k.RunEmailAsync());
        await _k.ElapseAsync(job, TimeSpan.FromMinutes(2));
        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("unknown [1:unknown]", await _k.ItemAsync(item));
        Assert.Equal("dead/outcome_unknown pointer dead after 2", await _k.JobAsync(job));
        Assert.Equal(1, _k.Probe.Calls);
    }

    /// <summary>A known limit (design F18): when Prepare's own answer is lost, the runtime does not know that a key was missing. It records an
    /// ordinary failure, so this attempt is followed by the ordinary backoff.</summary>
    [Fact]
    public async Task R1_h_a_lost_answer_of_prepare_itself_is_an_ordinary_retry()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await ExternalJobKit.CreateAsync(db, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        var (_, job) = await k.ScheduleAsync();
        k.Probe.EndWith = KeyMissing;
        k.Probe.OnPrepare = relay.ResetAll;

        Assert.Equal(JobStepOutcome.Retried, (await k.RunEmailAsync())!.Outcome);

        Assert.Single(k.Logs.Of(46002));
        Assert.Equal(1L, await k.H.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE job_id = $1 AND status = 'queued' AND available_at <= now()", job));
    }

    /// <summary>The hold is fenced like every renewal: a Worker whose lease was taken over holds nothing, records nothing and leaves the new
    /// claim as it is.</summary>
    [Fact]
    public async Task R1_i_a_worker_that_lost_its_lease_cannot_hold_the_new_claim()
    {
        var (item, _) = await _k.ScheduleAsync();
        var release = new TaskCompletionSource();
        _k.Probe.Provider = async _ =>
        {
            await release.Task;
            return ExternalStepResult.NotAccepted("try_later", providerAnswered: true, minimumRetryDelay: TwoHours);
        };
        var late = _k.RunEmailAsync();
        await _k.UntilAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", "the marker", item);
        await _k.ExpireLeasesAsync();
        var current = await _k.ClaimEmailAsync();

        release.SetResult();
        Assert.Equal(JobStepOutcome.Abandoned, (await late)!.Outcome);

        Assert.Equal(0, _k.Probe.Records);
        Assert.Equal("lease_lost", Assert.Single(_k.Logs.Of(46004)).Fields["Failure"]);
        Assert.Equal(1L, await _k.H.AdminScalarAsync(
            "SELECT count(*) FROM messaging.dispatch_queue WHERE id = $1 AND lease_token = $2 AND lease_until < now() + interval '3 minutes'", current.PointerId, current.LeaseToken));
    }

    /// <summary>Without a next attempt there is nothing to delay: the job ends at once, and when its queue update is lost the pointer is
    /// reconciled after the ordinary lease, not after two hours.</summary>
    [Fact]
    public async Task The_last_attempt_is_never_held()
    {
        var (item, job) = await _k.ScheduleAsync(ProbeJobs.SendOnce);
        _k.Probe.EndWith = KeyMissing;
        _k.H.Orchestrator.SkipQueueCompletion = static _ => true;

        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("failed", await _k.ItemAsync(item));
        Assert.Equal("dead/attempts_exhausted pointer running after 1", await _k.JobAsync(job));

        _k.H.Orchestrator.SkipQueueCompletion = null;
        await _k.ElapseAsync(job, TimeSpan.FromMinutes(3));
        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).Reconciled);
        Assert.Equal("dead/attempts_exhausted pointer dead after 1", await _k.JobAsync(job));
    }

    /// <summary>Without any failure the same bound holds, from the queue update.</summary>
    [Fact]
    public async Task The_delay_holds_when_nothing_fails()
    {
        var (item, job) = await _k.ScheduleAsync();
        _k.Probe.EndWith = KeyMissing;

        Assert.Equal(JobStepOutcome.Retried, (await _k.RunEmailAsync())!.Outcome);

        await AssertNextAttemptOnlyAfterTheDelayAsync(_k, item, job, "failed/handler_failed pointer queued");
    }

    // Blocking on purpose: the hook runs inside the recording's own transaction.
    private void Revoke(string column) =>
        _k.H.AdminExecAsync($"REVOKE UPDATE ({column}) ON messaging.dispatch_queue FROM docrelay_scheduler").GetAwaiter().GetResult();

    private Task GrantAsync(string column) => _k.H.AdminExecAsync($"GRANT UPDATE ({column}) ON messaging.dispatch_queue TO docrelay_scheduler");
}
