using System.Diagnostics;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D.2 (TC-11): a host that is stopped while a commit is in flight. A generic host (the Worker's host type) runs one
/// tenant transaction through the real executor on real PostgreSQL; its COMMIT is held inside a test-only deferred
/// trigger. With the production shutdown timeout the host waits for that commit and stops well within the timeout; the
/// second test is the negative control, a shutdown timeout below the wait. That both production hosts configure the
/// production value is asserted from their real compositions in <c>HostDatabaseLimitsTests</c>; the API host's own
/// in-flight request handling is not executed here.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class HostShutdownTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 656565;

    private readonly Guid _wa = Guid.CreateVersion7();
    private IsolatedDatabase db = null!;
    private MessagingHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(HostShutdownTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.AdminExecAsync("""
            CREATE FUNCTION tenancy_probe.shutdown_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.name LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(656565);
                PERFORM pg_advisory_unlock(656565);
              END IF;
              RETURN NULL;
            END $$;
            """);
        await _h.AdminExecAsync("""
            CREATE CONSTRAINT TRIGGER shutdown_hook AFTER INSERT ON tenancy_probe.parents
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.shutdown_hook();
            """);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    /// <summary>One tenant transaction started with the host; the host's stopping token is its request token.</summary>
    private sealed class CommitInFlight(IServiceProvider services, Guid workspace, string name) : BackgroundService
    {
        public TaskCompletionSource<int> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace);
                var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
                Result.SetResult(await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(async ct =>
                {
                    await probe.ExecuteInTenantTransactionAsync(async c =>
                    {
                        probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = workspace, Name = name });
                        await probe.SaveChangesAsync(c);
                    }, ct);
                    return TransactionOutcome.Commit(1);
                }, stoppingToken));
            }
            catch (Exception ex)
            {
                Result.TrySetException(ex);
            }
        }
    }

    private (IHost Host, CommitInFlight Work) Build(string name, TimeSpan shutdownTimeout)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = db.RuntimeConnectionString,
        });
        builder.Services.AddSingleton(HostDatabaseLimits.Worker);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = shutdownTimeout);
        builder.Services.AddDocRelayPersistence(builder.Configuration);
        builder.Services.AddTenantDbContext<ProbeDbContext>(ProbeDbContext.SchemaName);
        builder.Services.AddSingleton(sp => new CommitInFlight(sp, _wa, name));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CommitInFlight>());
        var host = builder.Build();
        return (host, host.Services.GetRequiredService<CommitInFlight>());
    }

    [Fact]
    public async Task A_host_stopped_during_a_commit_waits_for_it_and_stops_within_the_shutdown_timeout()
    {
        const string name = "commit-wait-host-stop";
        var (host, work) = Build(name, HostDatabaseLimits.ShutdownTimeout);
        using var _ = host;
        Task? stop = null;
        var watch = new Stopwatch();

        var running = await CommitHold.RunAsync(db.AdminConnectionString, CommitLock, "docrelay_app", async () =>
        {
            await host.StartAsync(Ct);
            return await work.Result.Task;
        }, async (_, _) =>
        {
            watch.Start();
            stop = host.StopAsync(CancellationToken.None); // the host is stopped while the COMMIT is in flight
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            Assert.False(stop.IsCompleted, "the host stopped without waiting for the commit in flight");
            Assert.False(work.Result.Task.IsCompleted);
        }, Ct);

        Assert.Equal(1, await running.WaitAsync(TimeSpan.FromSeconds(30), Ct)); // the commit ended with its result …
        await stop!.WaitAsync(TimeSpan.FromSeconds(30), Ct); // … and then the host stopped
        Assert.True(watch.Elapsed < HostDatabaseLimits.ShutdownTimeout, $"the host needed {watch.Elapsed} to stop");
        Assert.Equal(1L, await Parents(name));
    }

    /// <summary>The negative control: with a shutdown timeout below the commit's wait, the host gives up first and the
    /// commit in flight is left to itself (here it still commits once released).</summary>
    [Fact]
    public async Task A_shutdown_timeout_below_the_commit_wait_stops_the_host_before_the_commit_ends()
    {
        const string name = "commit-wait-host-gave-up";
        var (host, work) = Build(name, TimeSpan.FromSeconds(1));
        using var _ = host;

        var running = await CommitHold.RunAsync(db.AdminConnectionString, CommitLock, "docrelay_app", async () =>
        {
            await host.StartAsync(Ct);
            return await work.Result.Task;
        }, async (_, _) =>
        {
            await Record.ExceptionAsync(() => host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.False(work.Result.Task.IsCompleted, "the commit ended before the host gave up"); // abandoned by the host
        }, Ct);

        await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct)); // let it end before the host is disposed
        Assert.True(work.Result.Task.IsCompleted);
    }
}
