using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// Queue lanes, the lane gate and the lane's backpressure (ADR-016 Amendment A2; N01 design §4.6 and §10, PR 1 rows) on real PostgreSQL
/// with the real runtime and scheduler roles.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class JobLaneTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly ExternalStepResult Unavailable = ExternalStepResult.NotAccepted("connection_failed", providerUnavailable: true);

    private readonly ManualClock _clock = new();
    private IsolatedDatabase db = null!;
    private ExternalJobKit _k = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(JobLaneTests));
        _k = await ExternalJobKit.CreateAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    /// <summary>The lane's runner on a clock the test moves; the runtime itself keeps the database-aligned clock.</summary>
    private JobLaneRunner Runner(JobLaneOptions? options = null) =>
        new(JobLane.Email, _k.H.Orchestrator, new ProbeGate(_k.Probe), _k.H.Worker.GetRequiredService<JobRuntimeOptions>(), options ?? new JobLaneOptions(), _clock);

    private async Task<List<Guid>> ScheduleManyAsync(int count)
    {
        var jobs = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            jobs.Add((await _k.ScheduleAsync()).Job);
        }

        return jobs;
    }

    private Task<long> AttemptsAsync(string lane) =>
        _k.H.AdminScalarAsync("SELECT coalesce(sum(attempt_count), 0) FROM messaging.dispatch_queue WHERE lane = $1", lane);

    // ---------- T15, T16, T40: the gate and the separation ----------

    [Fact]
    public async Task T15_a_closed_gate_uses_no_email_attempt_and_the_default_lane_goes_on()
    {
        var (item, job) = await _k.ScheduleAsync();
        var note = await _k.ScheduleAsync(ProbeJobs.Note);
        _k.Probe.GateClosed = "Probe:Enabled";

        var report = await Runner().RunCycleAsync(Ct);
        await _k.H.DrainAsync();

        Assert.Equal(new JobLaneCycleReport(0, "Probe:Enabled", null), report);
        Assert.Equal((0L, "queued"), (await AttemptsAsync("email"), await _k.ItemAsync(item)));
        Assert.Equal("queued/- pointer queued after 0", await _k.JobAsync(job));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(note.Job));

        _k.Probe.GateClosed = null;
        Assert.Equal(1, (await Runner().RunCycleAsync(Ct)).Claimed);
        Assert.Equal("sent [1:sent]", await _k.ItemAsync(item));
    }

    [Fact]
    public async Task T40_a_gate_closed_during_a_step_stops_the_next_claim_and_the_step_is_recorded()
    {
        var first = await _k.ScheduleAsync();
        await ScheduleManyAsync(2);
        _k.Probe.Provider = _ =>
        {
            _k.Probe.GateClosed = "Probe:Enabled";
            return Task.FromResult(ExternalStepResult.Accepted);
        };

        var report = await Runner().RunCycleAsync(Ct);

        Assert.Equal(new JobLaneCycleReport(1, "Probe:Enabled", null), report);
        Assert.Equal("sent [1:sent]", await _k.ItemAsync(first.Item));
        Assert.Equal((1L, 1), (await AttemptsAsync("email"), _k.Probe.Calls));
    }

    /// <summary>The kill switch is answered at once, also while the lane is paused, when an operator is likely to use it. The pause itself is not forgotten.</summary>
    [Fact]
    public async Task T40_a_gate_closed_during_a_pause_is_reported_at_once()
    {
        await ScheduleManyAsync(2);
        _k.Probe.Provider = static _ => Task.FromResult(Unavailable);
        var runner = Runner();
        var until = (await runner.RunCycleAsync(Ct)).PausedUntil;
        Assert.NotNull(until);

        _k.Probe.GateClosed = "Probe:Enabled";
        Assert.Equal(new JobLaneCycleReport(0, "Probe:Enabled", null), await runner.RunCycleAsync(Ct));

        _k.Probe.GateClosed = null;
        Assert.Equal(new JobLaneCycleReport(0, null, until), await runner.RunCycleAsync(Ct));
        Assert.Equal(1L, await AttemptsAsync("email"));
    }

    [Fact]
    public async Task T16_a_blocked_email_step_does_not_delay_a_default_job()
    {
        var (item, _) = await _k.ScheduleAsync();
        var release = new TaskCompletionSource();
        _k.Probe.Provider = async _ =>
        {
            await release.Task;
            return ExternalStepResult.Accepted;
        };

        var email = Runner().RunCycleAsync(Ct);
        await _k.UntilAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", "the marker", item);
        var note = await _k.ScheduleAsync(ProbeJobs.Note); // queued while the email step is blocked
        Assert.Equal(1, (await _k.H.Orchestrator.RunOnceAsync(Ct)).Succeeded);

        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(note.Job));
        Assert.False(email.IsCompleted);
        release.SetResult();
        Assert.Equal(1, (await email).Claimed);
    }

    // ---------- T17: backpressure ----------

    [Fact]
    public async Task T17_an_unavailable_provider_costs_one_claim_per_pause_and_the_pause_doubles_to_its_cap()
    {
        await ScheduleManyAsync(8);
        _k.Probe.Provider = static _ => Task.FromResult(Unavailable);
        var runner = Runner(new JobLaneOptions { Pause = TimeSpan.FromSeconds(30), PauseCap = TimeSpan.FromMinutes(3) });

        foreach (var seconds in new[] { 30, 60, 120, 180, 180 })
        {
            var before = _k.Probe.Calls;
            var report = await runner.RunCycleAsync(Ct);
            Assert.Equal((1, _clock.GetUtcNow().AddSeconds(seconds)), (report.Claimed, report.PausedUntil!.Value));
            Assert.Equal(before + 1, _k.Probe.Calls);
            _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.Equal(0, (await runner.RunCycleAsync(Ct)).Claimed); // still paused
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.Accepted);
        Assert.Equal((8, (DateTimeOffset?)null), ((await runner.RunCycleAsync(Ct)) is var r ? r.Claimed : 0, r.PausedUntil));

        await ScheduleManyAsync(1);
        _k.Probe.Provider = static _ => Task.FromResult(Unavailable);
        Assert.Equal(_clock.GetUtcNow().AddSeconds(30), (await runner.RunCycleAsync(Ct)).PausedUntil); // an answer reset the pause
    }

    /// <summary>A rejected login is a definite answer and at the same time a failure of every request: it pauses the lane, the pauses
    /// still double, and it ends a run of uncertain results.</summary>
    [Fact]
    public async Task T17_an_answer_that_makes_the_provider_unavailable_pauses_the_lane_too()
    {
        await ScheduleManyAsync(6);
        var rejected = ExternalStepResult.NotAccepted("auth_failed", providerAnswered: true, providerUnavailable: true);
        _k.Probe.Provider = _ => Task.FromResult(rejected);
        var runner = Runner();

        foreach (var seconds in new[] { 30, 60, 120 })
        {
            var report = await runner.RunCycleAsync(Ct);
            Assert.Equal((1, _clock.GetUtcNow().AddSeconds(seconds)), (report.Claimed, report.PausedUntil ?? default));
            _clock.Advance(TimeSpan.FromSeconds(seconds));
        }

        var results = new Queue<ExternalStepResult>([ExternalStepResult.Unknown, ExternalStepResult.Unknown, rejected, ExternalStepResult.Unknown, ExternalStepResult.Unknown]);
        _k.Probe.Provider = _ => Task.FromResult(results.TryDequeue(out var next) ? next : ExternalStepResult.Accepted);
        Assert.Equal(3, (await runner.RunCycleAsync(Ct)).Claimed); // paused by the rejection, not by the count
        _clock.Advance(TimeSpan.FromMinutes(15));
        await runner.RunCycleAsync(Ct);
        Assert.Empty(results); // two more uncertain results after it did not pause the lane
    }

    [Fact]
    public async Task T17_a_provider_that_hangs_costs_three_jobs_then_one_per_pause()
    {
        await ScheduleManyAsync(10);
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.Unknown);
        var runner = Runner();

        Assert.Equal((3, 3), ((await runner.RunCycleAsync(Ct)).Claimed, _k.Probe.Calls));
        Assert.Equal((0, 3), ((await runner.RunCycleAsync(Ct)).Claimed, _k.Probe.Calls));
        foreach (var seconds in new[] { 30, 60 })
        {
            _clock.Advance(TimeSpan.FromSeconds(seconds));
            var before = _k.Probe.Calls;
            Assert.Equal((1, before + 1), ((await runner.RunCycleAsync(Ct)).Claimed, _k.Probe.Calls));
        }

        Assert.Equal(5L, await _k.H.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE lane = 'email' AND status = 'queued' AND attempt_count = 0"));
        _clock.Advance(TimeSpan.FromSeconds(120));
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.Accepted);
        Assert.Equal((5, null), ((await runner.RunCycleAsync(Ct)) is var r ? r.Claimed : 0, r.PausedUntil));
    }

    [Fact]
    public async Task T17_any_definite_answer_resets_the_count_and_only_provider_calls_of_different_jobs_count()
    {
        await ScheduleManyAsync(12);
        var results = new Queue<ExternalStepResult>(
        [
            ExternalStepResult.Unknown, ExternalStepResult.Unknown, ExternalStepResult.Refused("recipient_rejected", providerAnswered: true), // reset
            ExternalStepResult.Unknown, ExternalStepResult.Unknown, ExternalStepResult.NotAccepted("smtp_4xx", providerAnswered: true), // reset
            ExternalStepResult.Unknown, ExternalStepResult.NotAccepted("interrupted"), ExternalStepResult.Unknown, // no answer in between
            ExternalStepResult.Unknown,
        ]);
        _k.Probe.Provider = _ => Task.FromResult(results.Dequeue());

        var report = await Runner().RunCycleAsync(Ct);

        Assert.Equal((10, 0), (report.Claimed, results.Count)); // the pause comes with the third uncertain job since the last answer
        Assert.NotNull(report.PausedUntil);
    }

    [Fact]
    public async Task T39_unknown_results_without_a_provider_call_never_pause_the_lane()
    {
        await ScheduleManyAsync(6);
        _k.Probe.EndWith = ExternalStepResult.Unknown; // as an old open marker ends an attempt

        var report = await Runner().RunCycleAsync(Ct);

        Assert.Equal((6, null, 0), (report.Claimed, report.PausedUntil, _k.Probe.Calls));
    }

    [Fact]
    public async Task T17_one_bad_job_retried_again_and_again_never_pauses_the_lane()
    {
        await ScheduleManyAsync(1);
        _k.Probe.Provider = static _ => Task.FromResult(ExternalStepResult.NotAccepted("interrupted")); // no answer, eight attempts

        var report = await Runner().RunCycleAsync(Ct);

        Assert.Equal((8, null), (report.Claimed, report.PausedUntil));
    }

    // ---------- T18: the claims ----------

    [Fact]
    public async Task T18_the_eligible_claim_stays_in_its_lane_and_the_exhausted_claim_takes_every_lane()
    {
        var queuedDefault = (await _k.ScheduleAsync(ProbeJobs.Note)).Job;
        var expiredDefault = (await _k.ScheduleAsync(ProbeJobs.Note)).Job;
        var queuedEmail = (await _k.ScheduleAsync()).Job;
        var expiredEmail = (await _k.ScheduleAsync()).Job;
        await ExpiredRunningAsync(expiredDefault, attempts: 1);
        await ExpiredRunningAsync(expiredEmail, attempts: 1);

        var defaults = await _k.H.Queue.ClaimEligibleAsync(10, JobLane.Default, Ct);
        var emails = await _k.H.Queue.ClaimEligibleAsync(10, JobLane.Email, Ct);

        Assert.Equal(new HashSet<Guid> { queuedDefault, expiredDefault }, defaults.Select(p => p.JobId).ToHashSet());
        Assert.All(defaults, p => Assert.Equal(JobLane.Default, p.Lane));
        Assert.Equal(new HashSet<Guid> { queuedEmail, expiredEmail }, emails.Select(p => p.JobId).ToHashSet());
        Assert.All(emails, p => Assert.Equal(JobLane.Email, p.Lane));

        await ExpiredRunningAsync(expiredDefault, attempts: 8);
        await ExpiredRunningAsync(expiredEmail, attempts: 8);
        Assert.Equal(new HashSet<Guid> { expiredDefault, expiredEmail }, (await _k.H.Queue.ClaimExhaustedAsync(Ct)).Select(p => p.JobId).ToHashSet());
    }

    /// <summary>ADR-016 Q24 with lanes: exhausted email pointers never starve an eligible default job, and all of them are finalized
    /// although the email lane is closed.</summary>
    [Fact]
    public async Task Q24_exhausted_email_jobs_do_not_starve_the_default_lane_and_are_finalized_without_the_provider()
    {
        _k.Probe.GateClosed = "Probe:Enabled";
        foreach (var job in await ScheduleManyAsync(25))
        {
            await ExpiredRunningAsync(job, attempts: 8);
        }

        var note = (await _k.ScheduleAsync(ProbeJobs.Note)).Job;

        var first = await _k.H.Orchestrator.RunOnceAsync(Ct);

        Assert.Equal((10, 1), (first.DeadLettered, first.Succeeded)); // one bounded batch, and the eligible job in the same cycle
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(note));
        await _k.H.DrainAsync();
        Assert.Equal(25L, await _k.H.AdminScalarAsync("SELECT count(*) FROM messaging.jobs WHERE job_type = 'probe.send' AND status = 'dead' AND last_error_code = 'attempts_exhausted'"));
        Assert.Equal(0, _k.Probe.Calls);
    }

    private Task ExpiredRunningAsync(Guid job, int attempts) => _k.H.AdminExecAsync("""
        UPDATE messaging.dispatch_queue SET status = 'running', lease_token = gen_random_uuid(), lease_until = now() - interval '1 second', attempt_count = $2
        WHERE job_id = $1
        """, job, attempts);

    // ---------- T19: the roles ----------

    [Fact]
    public async Task T19_the_runtime_role_only_inserts_a_known_lane_and_the_scheduler_only_reads_it()
    {
        var (_, job) = await _k.ScheduleAsync();
        await using var app = new NpgsqlConnection(db.RuntimeConnectionString);
        await app.OpenAsync(Ct);
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.workspace_id', $1, false)", app))
        {
            scope.Parameters.Add(new NpgsqlParameter { Value = _k.Workspace.ToString() });
            await scope.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal("23514", await SqlStateAsync(app, $"INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, lane) VALUES ('{Guid.CreateVersion7()}', '{_k.Workspace}', '{job}', 'bulk')"));
        Assert.Equal("42501", await SqlStateAsync(app, "SELECT lane FROM messaging.dispatch_queue"));
        Assert.Equal("42501", await SqlStateAsync(app, "UPDATE messaging.dispatch_queue SET lane = 'default'"));

        await using var scheduler = new NpgsqlConnection(db.SchedulerConnectionString);
        await scheduler.OpenAsync(Ct);
        Assert.Equal("42501", await SqlStateAsync(scheduler, "UPDATE messaging.dispatch_queue SET lane = 'default'"));
        Assert.Null(await SqlStateAsync(scheduler, "SELECT lane FROM messaging.dispatch_queue"));
    }

    private static async Task<string?> SqlStateAsync(NpgsqlConnection connection, string sql)
    {
#pragma warning disable CA2100 // test-only SQL from constants and generated ids
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return (await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync(Ct)) as PostgresException)?.SqlState;
    }
}
