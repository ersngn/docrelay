using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>Regression tests for the F04 independent security review (M1–M3, L1–L4, L6).</summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class ReviewRegressionTests(PostgresFixture fixture) : IAsyncLifetime
{
    // Per-test database (xUnit creates a class instance per test): the dispatch queue is global by design
    // (ADR-016), so a test sees only its own pointers (D01 test infrastructure reliability).
    private IsolatedDatabase db = null!;

    private readonly Guid _wa = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ReviewRegressionTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
    }

    // Each item is disposed even if an earlier one fails; null when initialization stopped before creating it.
    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    [Fact]
    public async Task M1_a_slow_job_does_not_consume_other_pointers_attempts()
    {
        // Short lease (margin 1 s): the first consumer outlives the margin of any batch-claimed peer.
        await using var h = MessagingHarness.Create(db, options: new JobRuntimeOptions { Lease = TimeSpan.FromSeconds(3) });
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var parents = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            parents.Add((await h.CreateParentAsync(ws, $"m1-{i}", $"k-m1-{i}-00000000001")).Value);
        }

        await h.DrainAsync(); // publish jobs
        h.Faults.ConsumerDelay = TimeSpan.FromSeconds(2.5);
        await h.Orchestrator.RunOnceAsync(Ct);
        h.Faults.ConsumerDelay = TimeSpan.Zero;

        foreach (var parent in parents)
        {
            Assert.Equal(1L, await h.ChildrenOfAsync(parent));
        }

        Assert.Equal(0L, await h.AdminScalarAsync(
            "SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = $1 AND attempt_count > 1", ws));
    }

    [Fact]
    public async Task M2_one_failing_pointer_does_not_abort_the_cycle()
    {
        var leases = new ScriptedLeases();
        await using var h = MessagingHarness.Create(db, leases: leases);
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var first = (await h.CreateParentAsync(ws, "m2-a", "k-m2-a-000000000001")).Value;
        var second = (await h.CreateParentAsync(ws, "m2-b", "k-m2-b-000000000001")).Value;

        leases.ThrowOnCall.Add(leases.Calls + 1); // the first pointer's StartJob authorization throws
        var report = await h.Orchestrator.RunOnceAsync(Ct);

        Assert.True(report.Abandoned >= 1);
        Assert.True(report.Succeeded >= 1); // the other pointer was still processed in the same cycle
        await h.ExpireLeasesAsync(ws);
        await h.DrainAsync();
        Assert.Equal(1L, await h.ChildrenOfAsync(first));
        Assert.Equal(1L, await h.ChildrenOfAsync(second));
    }

    [Fact]
    public async Task M3_lock_timeout_applies_only_to_the_reservation_wait()
    {
        await using var h = MessagingHarness.Create(db);
        h.Api.GetRequiredService<DurableIdempotencyOptions>().LockTimeout = TimeSpan.FromMilliseconds(300);
        var ws = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(ws);
        var locked = (await h.CreateParentAsync(ws, "m3-locked", "k-m3-locked-0000001")).Value;

        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var tx = await admin.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("SELECT id FROM tenancy_probe.parents WHERE id = $1 FOR UPDATE", admin, tx))
        {
            hold.Parameters.Add(new NpgsqlParameter { Value = locked });
            await hold.ExecuteNonQueryAsync(Ct);
        }

        h.Faults.LockParent = locked;
        var pending = h.CreateParentAsync(ws, "m3-waits", "k-m3-waits-00000001");
        await Task.Delay(1000, Ct); // longer than the reservation lock_timeout
        await tx.CommitAsync(Ct);
        var result = await pending;

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task L1_a_query_after_a_command_in_the_same_scope_uses_a_fresh_connection()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<BuildingBlocks.Application.Cqrs.IDispatcher>();
        var created = await dispatcher.SendAsync(new CreateParent(_wa, "l1", MessagingHarness.Key("k-l1-key-0000000001", "l1")), Ct);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var count = await probe.ExecuteInTenantTransactionAsync(ct => probe.Parents.CountAsync(p => p.Id == created.Value, ct), Ct);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task L2_an_independent_transaction_is_refused_while_a_unit_of_work_is_active()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await uow.ExecuteAsync(async ct =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => probe.Database.BeginTransactionAsync(ct));
            return TransactionOutcome.Rollback(0);
        }, Ct);
    }

    [Fact]
    public async Task L3_a_claim_with_a_forged_attempt_number_is_not_authorized()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var claim = await _h.ClaimAsync(delivery);

        Assert.True(await _h.Queue.IsHeldAsync(claim, Ct));
        Assert.False(await _h.Queue.IsHeldAsync(claim with { Attempt = 999 }, Ct));
        Assert.False((await _h.SendWorkerAsync(new StartJobCommand(claim with { Attempt = 999 }))).IsSuccess);
        Assert.Equal(0, (await _h.JobStateAsync(delivery)).Fence);
    }

    [Fact]
    public async Task L4_repeated_start_after_the_claim_recorded_a_retry_is_superseded()
    {
        var (parent, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var claim = await _h.ClaimAsync(delivery);
        await _h.SendWorkerAsync(new StartJobCommand(claim));
        Assert.Equal(CompleteJobResult.Completed,
            (await _h.SendWorkerAsync(new CompleteJobCommand(claim, JobCompletionKind.RetryScheduled, JobErrorCodes.HandlerFailed))).Value.Result);

        var again = await _h.SendWorkerAsync(new StartJobCommand(claim));

        Assert.Equal(StartJobResult.Superseded, again.Value.Result);
        Assert.Equal("failed", (await _h.JobStateAsync(delivery)).Status);
        Assert.Equal(0L, await _h.ChildrenOfAsync(parent));
    }

    [Fact]
    public async Task L6_max_attempts_is_bounded()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET max_attempts = 21 WHERE job_id = $1", delivery));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }
}
