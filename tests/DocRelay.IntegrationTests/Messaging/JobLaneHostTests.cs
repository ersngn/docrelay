using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// INV-3 (N01 design §4.6, matrix T15 and T16) on the real Worker host: its own hosted loops claim the lanes, one loop per lane. The
/// runner-level behaviour is in <see cref="JobLaneTests"/>.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class JobLaneHostTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private ExternalJobKit _k = null!; // schedules jobs; its own Worker graph runs nothing here

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(JobLaneHostTests));
        _k = await ExternalJobKit.CreateAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    /// <summary>Hosted services stop one after the other in reverse order: this one stops right before the lane loops.</summary>
    private sealed class StopReached : IHostedService
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => _reached.Task;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _reached.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private IHost Worker(EventCapture logs, StopReached? reached = null)
    {
        var builder = WorkerHost.CreateBuilder(["--environment", Environments.Development,
            $"--ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}", db.RuntimeConnectionString,
            $"--ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}", db.SchedulerConnectionString]);
        builder.Logging.ClearProviders().AddProvider(logs);
        builder.Services.Configure<HostOptions>(static o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
        builder.Services.AddTenantDbContext<ProbeDbContext>(ProbeDbContext.SchemaName);
        builder.Services.AddSingleton(_k.Probe);
        builder.Services.AddModuleJobType(ProbeJobs.Send).AddModuleJobType(ProbeJobs.Note);
        builder.Services.AddExternalJob<ProbeSendHandler, ProbeExecutor>(ProbeJobs.Send).AddDatabaseJob<ProbeNoteHandler>(ProbeJobs.Note);
        builder.Services.ReplaceEmailGate<ProbeGate>();
        if (reached is not null)
        {
            var lanes = builder.Services.Single(static d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Name == "JobLaneService");
            builder.Services.Insert(builder.Services.IndexOf(lanes) + 1, ServiceDescriptor.Singleton<IHostedService>(reached));
        }

        return builder.Build();
    }

    private Task UntilJobAsync(Guid job, string status) =>
        _k.UntilAsync($"SELECT count(*) FROM messaging.jobs WHERE id = $1 AND status = '{status}'", $"the job {status}", job);

    [Fact]
    public async Task The_worker_completes_a_default_job_while_its_email_loop_is_blocked_in_a_step()
    {
        var release = new TaskCompletionSource();
        _k.Probe.Provider = async _ =>
        {
            await release.Task;
            return ExternalStepResult.Accepted;
        };
        using var host = Worker(new EventCapture());
        await host.StartAsync(Ct);
        try
        {
            var email = await _k.ScheduleAsync();
            await _k.UntilAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", "the Worker claiming the email job", email.Item);
            var note = await _k.ScheduleAsync(ProbeJobs.Note); // queued only now, while the email loop is blocked

            await UntilJobAsync(note.Job, "succeeded");
            Assert.Equal("running/- pointer running after 1", await _k.JobAsync(email.Job));

            release.SetResult();
            await UntilJobAsync(email.Job, "succeeded");
            Assert.Equal("sent [1:sent]", await _k.ItemAsync(email.Item));
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync(Ct);
        }
    }

    /// <summary>A lane that is open from the start says so, once: an operator who has just switched it on, and <c>pnpm dev</c>, must not have to read silence as "open".</summary>
    [Fact]
    public async Task The_worker_reports_a_lane_that_is_open_from_the_start_once()
    {
        var logs = new EventCapture();
        using var host = Worker(logs);
        await host.StartAsync(Ct);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!logs.Of(46102).Any())
            {
                Assert.True(DateTime.UtcNow < deadline, "the open lane was never reported");
                await Task.Delay(20, Ct);
            }

            await Task.Delay(TimeSpan.FromSeconds(2.5), Ct); // more than two polls
            Assert.Single(logs.Of(46102));
            Assert.Empty(logs.Of(46101));
        }
        finally
        {
            await host.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task The_worker_logs_a_closed_lane_once_uses_no_attempt_and_claims_when_it_opens()
    {
        var logs = new EventCapture();
        _k.Probe.GateClosed = "Probe:Enabled";
        using var host = Worker(logs);
        await host.StartAsync(Ct);
        try
        {
            var email = await _k.ScheduleAsync();
            var note = await _k.ScheduleAsync(ProbeJobs.Note);
            await UntilJobAsync(note.Job, "succeeded");
            await Task.Delay(TimeSpan.FromSeconds(2.5), Ct); // more than two polls of the closed lane
            Assert.Equal("queued/- pointer queued after 0", await _k.JobAsync(email.Job));
            Assert.Equal("Probe:Enabled", Assert.Single(logs.Of(46101)).Fields["Reason"]);

            _k.Probe.GateClosed = null;
            await UntilJobAsync(email.Job, "succeeded");
            var deadline = DateTime.UtcNow.AddSeconds(15); // the loop writes the event after the cycle that ran the job has returned
            while (!logs.Of(46102).Any())
            {
                Assert.True(DateTime.UtcNow < deadline, "the opened lane was never logged");
                await Task.Delay(20, Ct);
            }

            Assert.Single(logs.Of(46101));
        }
        finally
        {
            await host.StopAsync(Ct);
        }
    }

    /// <summary>T27 on the host: stopping it during a step waits for the step and its recording.</summary>
    [Fact]
    public async Task Stopping_the_worker_during_a_step_still_records_its_result()
    {
        var release = new TaskCompletionSource();
        _k.Probe.Provider = async _ =>
        {
            await release.Task;
            return ExternalStepResult.Accepted;
        };
        var reached = new StopReached();
        using var host = Worker(new EventCapture(), reached);
        await host.StartAsync(Ct);
        var email = await _k.ScheduleAsync();
        await _k.UntilAsync("SELECT count(*) FROM tenancy_probe.children WHERE parent_id = $1", "the Worker claiming the email job", email.Item);

        var stop = host.StopAsync(Ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct); // the services registered after the lanes stopped: the lanes are next
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.False(stop.IsCompleted, "the Worker stopped without waiting for the step in flight");
        release.SetResult();
        await stop;

        Assert.Equal("sent [1:sent]", await _k.ItemAsync(email.Item));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(email.Job));
        Assert.Equal(1, _k.Probe.Calls);
    }
}
