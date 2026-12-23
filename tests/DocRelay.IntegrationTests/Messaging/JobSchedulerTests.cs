using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary><see cref="IJobScheduler"/> (ADR-016 Amendment A2, ADR-019 Amendment A1; N01 matrix T35 and the scheduling part of T22).</summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class JobSchedulerTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private ExternalJobKit _k = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(JobSchedulerTests));
        _k = await ExternalJobKit.CreateAsync(db);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    private Task<long> JobsAsync() => _k.H.AdminScalarAsync("SELECT count(*) FROM messaging.jobs WHERE workspace_id = $1", _k.Workspace);

    [Fact]
    public async Task A_job_carries_its_declared_type_lane_attempts_and_key_and_nothing_else()
    {
        var item = Guid.CreateVersion7();
        var at = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.FromHours(3)); // any offset names the same instant
        var job = await _k.InWorkspaceAsync(async (services, ct) =>
            TransactionOutcome.Commit(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(ProbeJobs.SendOnce, item, at, ct)));

        Assert.Equal(1L, await _k.H.AdminScalarAsync("""
            SELECT count(*) FROM messaging.jobs j JOIN messaging.dispatch_queue q ON q.job_id = j.id AND q.workspace_hint_id = j.workspace_id
            WHERE j.id = $1 AND j.workspace_id = $2 AND j.job_type = 'probe.send_once' AND j.resource_id = $3 AND j.payload = '{}'::jsonb
              AND j.idempotency_key = 'probe.send_once:' || replace($3::text, '-', '') AND j.status = 'queued'
              AND q.lane = 'email' AND q.max_attempts = 1 AND q.attempt_count = 0 AND q.available_at = $4
            """, job, _k.Workspace, item, at.ToUniversalTime()));
    }

    [Fact]
    public async Task T22_the_job_rolls_back_with_the_business_change()
    {
        var item = Guid.CreateVersion7();
        await _k.InWorkspaceAsync(async (services, ct) =>
        {
            await _k.AddItemAsync(services, item, ct);
            return TransactionOutcome.Rollback(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(ProbeJobs.Send, item, null, ct));
        });

        Assert.Equal((0L, 0L, 0L), (await JobsAsync(),
            await _k.H.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = $1", _k.Workspace),
            await _k.H.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE id = $1", item)));
    }

    [Fact]
    public async Task Without_a_unit_of_work_nothing_is_scheduled()
    {
        await using var scope = _k.H.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_k.Workspace);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IJobScheduler>().ScheduleAsync(ProbeJobs.Send, Guid.CreateVersion7(), null, Ct));
        Assert.Equal(0L, await JobsAsync());
    }

    [Fact]
    public async Task T35_only_the_registered_declaration_is_accepted_not_one_with_the_same_name()
    {
        var copy = new ModuleJobType(ProbeJobs.Send.Name, JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous, executionBudget: TimeSpan.FromSeconds(1));
        var unknown = new ModuleJobType("probe.other", JobLane.Default, ExternalOutcomePolicy.None);

        foreach (var type in new[] { copy, unknown })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => _k.InWorkspaceAsync(async (services, ct) =>
                TransactionOutcome.Commit(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(type, Guid.CreateVersion7(), null, ct))));
        }

        Assert.Equal(0L, await JobsAsync());
    }

    [Fact]
    public async Task T35_a_second_job_of_a_type_for_one_resource_is_refused_and_another_type_is_not()
    {
        var (item, _) = await _k.ScheduleAsync();

        var error = await Record.ExceptionAsync(() => _k.InWorkspaceAsync(async (services, ct) =>
            TransactionOutcome.Commit(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(ProbeJobs.Send, item, null, ct))));
        Assert.Equal("23505", Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(error).InnerException).SqlState);

        await _k.InWorkspaceAsync(async (services, ct) =>
            TransactionOutcome.Commit(await services.GetRequiredService<IJobScheduler>().ScheduleAsync(ProbeJobs.Note, item, null, ct)));
        Assert.Equal(2L, await JobsAsync()); // the key carries the type
    }
}
