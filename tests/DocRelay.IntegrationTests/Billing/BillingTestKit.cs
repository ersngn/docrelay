using DocRelay.Billing.Application.Trials;
using DocRelay.Billing.Contracts;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using DocRelay.Worker;
using DocRelay.Workspaces.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// B01 kit: the W01 kit (real business sessions and persistence on an isolated PostgreSQL 17.8 database with the runtime roles)
/// with one API host, the real Worker composition on the same database (its F04 orchestrator delivers <c>WorkspaceCreated</c>
/// to <c>billing.trial-provisioning</c>), and a direct call of the consumer in a tenant unit of work of the API composition
/// (for redelivery, concurrency and fault cases the inbox would otherwise hide). Synthetic data only.
/// </summary>
internal sealed class BillingTestKit : IAsyncDisposable
{
    private static readonly string[] DevelopmentArgs = ["--environment", Environments.Development];
    private IHost? _worker;

    private BillingTestKit(WorkspaceTestKit workspaces, TestApiHost host)
    {
        Workspaces = workspaces;
        Host = host;
    }

    public WorkspaceTestKit Workspaces { get; }

    public TestApiHost Host { get; }

    public IsolatedDatabase Db => Workspaces.Db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<BillingTestKit> CreateAsync(PostgresFixture fixture, string owner)
    {
        var workspaces = await WorkspaceTestKit.CreateAsync(fixture, owner);
        return new BillingTestKit(workspaces, await workspaces.StartAsync());
    }

    /// <summary>A signed-in owner and a workspace created through the API in <paramref name="country"/> (not yet provisioned).</summary>
    public async Task<(SignedInUser Owner, Guid WorkspaceId)> WorkspaceAsync(string country = "TR")
    {
        var owner = await Workspaces.SignedInUserAsync(Host);
        using var created = await WorkspaceTestKit.CreateAsync(owner.Browser, WorkspaceTestKit.NewKey(), WorkspaceTestKit.Body(country: country));
        return (owner, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    /// <summary>A second signed-in user with a membership in <paramref name="workspaceId"/>.</summary>
    public async Task<SignedInUser> MemberAsync(Guid workspaceId, string role, string status = "active")
    {
        var user = await Workspaces.SignedInUserAsync(Host);
        await WorkspaceFixtures.AddMemberAsync(Db, workspaceId, user.UserId, role, status);
        return user;
    }

    /// <summary>Drains every queued job with the real Worker composition; returns the number of claims.</summary>
    public async Task<int> DrainWorkerAsync()
    {
        _worker ??= WorkerHost.CreateBuilder([.. DevelopmentArgs,
            $"--ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}", Db.RuntimeConnectionString,
            $"--ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}", Db.ControlConnectionString,
            $"--ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}", Db.SchedulerConnectionString]).Build();
        var orchestrator = _worker.Services.GetRequiredService<JobOrchestrator>();
        var claimed = 0;
        for (var cycle = 0; cycle < 20; cycle++)
        {
            var report = await orchestrator.RunOnceAsync(Ct);
            claimed += report.Claimed;
            if (report.Claimed == 0)
            {
                return claimed;
            }
        }

        return claimed;
    }

    /// <summary>
    /// Calls the consumer once, in its own tenant unit of work of the API composition scoped to <paramref name="scopeWorkspace"/>
    /// (as the delivery job does), with a new event id. A failure result rolls back; an exception propagates (after rollback).
    /// <paramref name="beforeCommit"/> runs after the effect, before the commit.
    /// </summary>
    public async Task<Result<bool>> DeliverAsync(Guid scopeWorkspace, Guid? payloadWorkspace = null, Func<Task>? beforeCommit = null)
    {
        using var scope = Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(scopeWorkspace);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var handler = scope.ServiceProvider.GetRequiredService<TrialProvisioningHandler>();
        var target = payloadWorkspace ?? scopeWorkspace;
        var context = new IntegrationEventContext(Guid.CreateVersion7(), WorkspaceCreated.Name, WorkspaceCreated.SchemaVersion, scopeWorkspace,
            new IntegrationEventMetadata(target, 1, Guid.CreateVersion7()), DateTimeOffset.UtcNow);
        return await unitOfWork.ExecuteAsync(async ct =>
        {
            var result = await handler.HandleAsync(context, new WorkspaceCreated(target, Guid.CreateVersion7(), DateTimeOffset.UtcNow), ct);
            if (result.IsSuccess && beforeCommit is not null)
            {
                await beforeCommit();
            }

            return result.IsSuccess ? TransactionOutcome.Commit(result) : TransactionOutcome.Rollback(result);
        }, Ct);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the quota port (and the scope's services) in one tenant unit of work of
    /// <paramref name="host"/> (default: the kit's host) scoped to <paramref name="workspaceId"/>, as a gated command would.
    /// It commits unless <paramref name="rollback"/>; <paramref name="beforeCommit"/> runs after the work, before the commit.
    /// </summary>
    public async Task<T> InUnitOfWorkAsync<T>(Guid workspaceId, Func<IUsageReservations, IServiceProvider, CancellationToken, Task<T>> work,
        bool rollback = false, Func<Task>? beforeCommit = null, TestApiHost? host = null)
    {
        using var scope = (host ?? Host).Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspaceId);
        var port = scope.ServiceProvider.GetRequiredService<IUsageReservations>();
        return await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
        {
            var result = await work(port, scope.ServiceProvider, ct);
            if (beforeCommit is not null)
            {
                await beforeCommit();
            }

            return rollback ? TransactionOutcome.Rollback(result) : TransactionOutcome.Commit(result);
        }, Ct);
    }

    /// <summary>
    /// Waits until at least <paramref name="sessions"/> sessions of the isolated database wait on a lock
    /// (<c>pg_stat_activity</c>), never a timing assumption.
    /// </summary>
    public async Task WaitForLockWaitAsync(int sessions = 1)
    {
        // A deadline, not a count of polls: opening many pooled sessions on a loaded machine can take seconds. It stays
        // below the runtime statement_timeout (15 s), so a holder never outlives its own waiters' bound.
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (await Admin.ScalarAsync<long>(Db, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") >= sessions)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"Fewer than {sessions} sessions waited on a lock.");
    }

    public async ValueTask DisposeAsync()
    {
        _worker?.Dispose();
        await Workspaces.DisposeAsync();
    }
}
