using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.GeneratedSql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// The SQL that EF Core generates for the two restricted messaging updates (P1-F: the idempotency receipt and the job
/// state), captured while the real flows run as <c>docrelay_app</c> on PostgreSQL. A statement outside the column grants
/// fails here with a permission error; the assertions pin what the statements set, that the fence and the version are
/// computed by the database, and that nothing is read back.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class MessagingGeneratedSqlTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly CommandCapture _capture = new();
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly Guid _wb = Guid.CreateVersion7();
    private IsolatedDatabase db = null!;
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(MessagingGeneratedSqlTests));
        _h = MessagingHarness.Create(db, configure: services =>
            services.ConfigureDbContext<MessagingDbContext>(options => options.AddInterceptors(_capture)));
        await _h.SeedWorkspaceAsync(_wa);
        await _h.SeedWorkspaceAsync(_wb);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    [Fact]
    public async Task The_idempotency_receipt_sets_exactly_its_two_columns_and_returns_nothing()
    {
        _capture.Clear();
        var parent = await _h.CreateParentAsync(_wa, "receipt", "k-p1f-receipt-000001");

        Assert.True(parent.IsSuccess);
        var update = Single(_capture.Commands, "UPDATE messaging.idempotency_requests");
        Assert.Equal(["resource_id", "status_code"], Sorted(SetColumns(update)));
        Assert.Matches(@"WHERE i\.workspace_id = @\w+ AND i\.id = @\w+$", update.Trim());
        Assert.DoesNotContain("RETURNING", update, StringComparison.OrdinalIgnoreCase);
        // The receipt the statement wrote, read back by the administrator.
        Assert.Equal(1L, await _h.AdminScalarAsync(
            "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1 AND resource_id = $2 AND status_code = 201", _wa, parent.Value));
    }

    [Fact]
    public async Task The_job_state_update_lets_the_database_compute_the_fence_and_the_version()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);
        var pointer = await _h.ClaimAsync(delivery);
        _capture.Clear();

        Assert.Equal(StartJobResult.Started, (await _h.SendWorkerAsync(new StartJobCommand(pointer))).Value.Result);

        var update = Single(_capture.Commands, "UPDATE messaging.jobs");
        Assert.Equal(["attempt_fence", "last_error_code", "status", "version"], Sorted(SetColumns(update)));
        Assert.Matches(@"attempt_fence = GREATEST\(j\.attempt_fence, @\w+\)", update);
        Assert.Matches(@"version = j\.version \+ 1\b", update);
        Assert.Matches(@"WHERE j\.workspace_id = @\w+ AND j\.id = @\w+$", update.Trim());
        Assert.DoesNotContain("RETURNING", update, StringComparison.OrdinalIgnoreCase);
        var state = await _h.JobStateAsync(delivery);
        Assert.Equal(("running", 1, 2L), (state.Status, state.Fence, state.Version));
    }

    /// <summary>
    /// The statement itself, as the real role: a lower attempt never moves the fence back, every call advances the version
    /// by one, and the affected-row count is 1 for the workspace's own job and 0 for another workspace's job.
    /// </summary>
    [Fact]
    public async Task The_job_state_update_never_lowers_the_fence_and_reports_the_rows_it_changed()
    {
        var (_, delivery) = await _h.ParentWithQueuedDeliveryAsync(_wa);

        Assert.Equal(1, await SetAsync(_wa, delivery, "running", attemptFence: 5, errorCode: null));
        Assert.Equal(("running", 5, 2L, null), await _h.JobStateAsync(delivery));

        Assert.Equal(1, await SetAsync(_wa, delivery, "failed", attemptFence: 3, errorCode: "synthetic_code"));
        Assert.Equal(("failed", 5, 3L, "synthetic_code"), await _h.JobStateAsync(delivery));

        // Another workspace's scope: the row is not visible, so nothing changes and the count says so.
        Assert.Equal(0, await SetAsync(_wb, delivery, "succeeded", attemptFence: 9, errorCode: null));
        Assert.Equal(0, await SetAsync(_wa, Guid.CreateVersion7(), "succeeded", attemptFence: 9, errorCode: null));
        Assert.Equal(("failed", 5, 3L, "synthetic_code"), await _h.JobStateAsync(delivery));
    }

    private async Task<int> SetAsync(Guid workspace, Guid job, string status, int attemptFence, string? errorCode)
    {
        await using var scope = _h.Worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        return await messaging.ExecuteInTenantTransactionAsync(ct => JobRows.SetAsync(messaging, job, status, attemptFence, errorCode, ct), Ct);
    }
}
