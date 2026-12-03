using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-E: commit cancellation semantics of both tenant transaction mechanisms (the pipeline's tenant unit of work and the
/// standalone <c>ExecuteInTenantTransactionAsync</c>), on real PostgreSQL with the real runtime role. A deferred
/// constraint trigger installed on this test's isolated database runs <b>inside COMMIT</b>: for <c>commit-wait*</c>
/// rows it waits on an advisory lock the test holds (so the test can observe the backend executing COMMIT and cancel the
/// request token at that exact point), for <c>commit-fail*</c> rows it raises (a genuine commit failure).
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantCommitCancellationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 424242;

    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly Guid _wb = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantCommitCancellationTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.SeedWorkspaceAsync(_wb);
        await AdminAsync("""
            CREATE FUNCTION tenancy_probe.commit_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.name LIKE 'commit-wait%' THEN
                PERFORM pg_advisory_lock(424242);
                PERFORM pg_advisory_unlock(424242);
              ELSIF NEW.name LIKE 'commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure';
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER commit_hook AFTER INSERT ON tenancy_probe.parents
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.commit_hook();
            """);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private async Task AdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    private Task<long> Parents(string name) =>
        _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private Task<long> Messaging(string table) => _h.AdminScalarAsync($"SELECT count(*) FROM messaging.{table} WHERE workspace_id = $1", _wa);

    private async Task<Result<Guid>> SendAsync(string name, string key, CancellationToken cancellationToken)
    {
        await using var scope = _h.Api.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .SendAsync(new CreateParent(_wa, name, MessagingHarness.Key(key, name)), cancellationToken);
    }

    private Task<Guid> StandaloneInsertAsync(string name, CancellationToken cancellationToken) => StandaloneInsertAsync(_h, name, cancellationToken);

    private async Task<Guid> StandaloneInsertAsync(MessagingHarness harness, string name, CancellationToken cancellationToken)
    {
        await using var scope = harness.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        Assert.False(scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().IsActive); // the standalone path commits itself
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var id = Guid.CreateVersion7();
        return await probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = id, WorkspaceId = _wa, Name = name });
            await Task.CompletedTask;
            return id;
        }, cancellationToken);
    }

    // ---------- A. Cancellation before the commit starts ----------

    [Fact]
    public async Task A_pipeline_cancellation_before_commit_rolls_back_the_effect_outbox_and_idempotency()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _h.Faults.AfterWrites = request.Cancel; // every write is done (parent, outbox, job, reservation); the commit has not started

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("a-cancelled", "k-p1e-a-000000001", request.Token));
        _h.Faults.AfterWrites = null;

        Assert.Equal(0L, await Parents("a-cancelled"));
        Assert.Equal(0L, await Messaging("outbox_messages"));
        Assert.Equal(0L, await Messaging("jobs"));
        Assert.Equal(0L, await Messaging("idempotency_requests"));
    }

    [Fact]
    public async Task A_standalone_cancellation_before_commit_rolls_back()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StandaloneInsertAsync("a-standalone", request.Token));
        Assert.Equal(0L, await Parents("a-standalone"));
    }

    [Fact]
    public async Task A_standalone_cancellation_after_save_changes_but_before_commit_rolls_back()
    {
        // The only window the pre-commit check covers: SaveChanges completed, the commit has not started.
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _h.Faults.AfterSave = request.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StandaloneInsertAsync("a-after-save", request.Token));
        _h.Faults.AfterSave = null;

        Assert.Equal(0L, await Parents("a-after-save"));
    }

    // ---------- B. Cancellation after the commit started ----------

    /// <summary>
    /// Holds the commit lock, starts <paramref name="operation"/>, waits until its backend is executing COMMIT (blocked in
    /// the deferred trigger), cancels the request token, gives a cancellation up to 2 s to reach the server (it would end
    /// the wait), then releases the lock. The proof is the final state, not the delay: the commit completes.
    /// </summary>
    private Task<Task<T>> CancelDuringCommitAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationTokenSource request) =>
        DuringCommitAsync(operation, request.Token, async _ =>
        {
            await request.CancelAsync();
            return true;
        });

    /// <summary>
    /// Holds the commit lock, starts <paramref name="operation"/>, waits until its backend executes COMMIT (blocked in
    /// the deferred trigger), runs <paramref name="atCommit"/> (it returns whether a server-side effect should be awaited),
    /// waits up to 2 s for the waiting COMMIT to end, then releases the lock.
    /// </summary>
    private async Task<Task<T>> DuringCommitAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token, Func<NpgsqlConnection, Task<bool>> atCommit)
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({CommitLock})", admin))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        var running = operation(token);
        Assert.True(await WaitAsync(admin, "COMMIT waits in the deferred trigger", """
            SELECT count(*) > 0 FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid
            WHERE l.locktype = 'advisory' AND NOT l.granted AND a.query = 'COMMIT' AND a.datname = current_database()
            """, TimeSpan.FromSeconds(30)));
        await atCommit(admin);
        await WaitAsync(admin, "the waiting COMMIT ended", """
            SELECT NOT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_database d ON d.oid = l.database
                               WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database())
            """, TimeSpan.FromSeconds(2));
        await using (var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({CommitLock})", admin))
        {
            await release.ExecuteNonQueryAsync(Ct);
        }

        return running;
    }

    private static async Task<bool> WaitAsync(NpgsqlConnection admin, string what, string sql, TimeSpan timeout)
    {
        _ = what;
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
#pragma warning disable CA2100 // test-only constant SQL
            await using var command = new NpgsqlCommand(sql, admin);
#pragma warning restore CA2100
            if (await command.ExecuteScalarAsync(Ct) is true)
            {
                return true;
            }

            await Task.Delay(20, Ct);
        }

        return false;
    }

    [Fact]
    public async Task B_pipeline_cancellation_after_commit_started_does_not_abandon_the_commit()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = await CancelDuringCommitAsync(ct => SendAsync("commit-wait-pipeline", "k-p1e-b-000000001", ct), request);

        var result = await running;

        Assert.True(result.IsSuccess); // committed and reported as committed
        Assert.Equal(1L, await Parents("commit-wait-pipeline"));
        Assert.Equal(1L, await Messaging("outbox_messages"));
        Assert.Equal(1L, await Messaging("idempotency_requests"));
    }

    [Fact]
    public async Task B_standalone_cancellation_after_commit_started_does_not_abandon_the_commit()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = await CancelDuringCommitAsync(ct => StandaloneInsertAsync("commit-wait-standalone", ct), request);

        await running;

        Assert.Equal(1L, await Parents("commit-wait-standalone"));
    }

    // ---------- C. SaveChanges failure ----------

    [Fact]
    public async Task C_a_failing_save_changes_rolls_back_every_write_and_returns_no_success()
    {
        _h.Faults.ForeignWorkspace = _wb; // RLS WITH CHECK rejects a row of another workspace
        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync("c-foreign", "k-p1e-c-000000001", Ct));
        _h.Faults.ForeignWorkspace = null;

        Assert.Equal(0L, await Parents("c-foreign"));
        Assert.Equal(0L, await Messaging("idempotency_requests"));
        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE workspace_id = $1", _wb));
    }

    // ---------- D. Commit failure ----------

    [Fact]
    public async Task D_a_failing_commit_propagates_and_nothing_is_committed()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync("commit-fail-pipeline", "k-p1e-d-000000001", Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => StandaloneInsertAsync("commit-fail-standalone", Ct));

        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name LIKE 'commit-fail%'"));
        Assert.Equal(0L, await Messaging("outbox_messages"));
        Assert.Equal(0L, await Messaging("idempotency_requests"));
    }

    /// <summary>
    /// D, ambiguous outcome: the connection is lost while COMMIT executes (backend terminated). The client cannot know the
    /// outcome; it must see a failure, never a success, and nothing is retried. Here the server had not finished the
    /// commit, so nothing is committed; a later unit of work on the same single-connection pool works normally.
    /// </summary>
    [Fact]
    public async Task D_a_connection_lost_during_commit_is_reported_as_a_failure_never_as_success()
    {
        await using var single = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1);
        Task<bool> Terminate(NpgsqlConnection admin) => TerminateCommittingBackendAsync(admin);

        var pipeline = await DuringCommitAsync(ct => SendThroughAsync(single, "commit-wait-lost-pipeline", "k-p1e-d-000000002", ct), Ct, Terminate);
        await Assert.ThrowsAnyAsync<Exception>(() => pipeline);
        var standalone = await DuringCommitAsync(ct => StandaloneInsertAsync(single, "commit-wait-lost-standalone", ct), Ct, Terminate);
        await Assert.ThrowsAnyAsync<Exception>(() => standalone);

        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name LIKE 'commit-wait-lost%'"));
        Assert.True((await SendThroughAsync(single, "after-lost", "k-p1e-d-000000003", Ct)).IsSuccess); // the pool recovered
        Assert.Equal(1L, await Parents("after-lost"));
    }

    private static async Task<bool> TerminateCommittingBackendAsync(NpgsqlConnection admin)
    {
        await using var kill = new NpgsqlCommand("""
            SELECT pg_terminate_backend(a.pid) FROM pg_stat_activity a
            WHERE a.query = 'COMMIT' AND a.wait_event_type = 'Lock' AND a.datname = current_database()
            """, admin);
        await kill.ExecuteNonQueryAsync(Ct);
        return true;
    }

    // ---------- E. Tenant isolation after cancellation ----------

    /// <summary>
    /// On a single pooled runtime connection: a row committed for workspace A by a commit that was cancelled while
    /// running (and therefore completed), then the reused physical connection carries no workspace setting outside a
    /// transaction, and a unit of work for workspace B sees B's scope only and none of A's rows under RLS.
    /// </summary>
    [Fact]
    public async Task E_after_a_cancellation_during_commit_the_reused_connection_leaks_no_scope_or_rows()
    {
        await using var single = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = await CancelDuringCommitAsync(ct => SendThroughAsync(single, "commit-wait-isolation", "k-p1e-e-000000001", ct), request);
        Assert.True((await running).IsSuccess);
        Assert.Equal(1L, await Parents("commit-wait-isolation")); // workspace A has a committed row

        var source = single.Api.GetRequiredService<RuntimeDataSource>().DataSource;
        await using (var reused = await source.OpenConnectionAsync(Ct))
        await using (var probe = new NpgsqlCommand("SELECT coalesce(current_setting('app.workspace_id', true), '')", reused))
        {
            Assert.Equal("", (string)(await probe.ExecuteScalarAsync(Ct))!); // nothing survives on the reused connection
        }

        await using var next = single.Api.CreateAsyncScope();
        next.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wb);
        var uow = next.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var context = next.ServiceProvider.GetRequiredService<ProbeDbContext>();
        await uow.BeginAsync(Ct);
        var (setting, visible) = await context.ExecuteInTenantTransactionAsync(async ct => (
            (await context.Database.SqlQuery<string>($"SELECT current_setting('app.workspace_id', true) AS \"Value\"").ToListAsync(ct)).Single(),
            await context.Parents.CountAsync(ct)), Ct);
        await uow.RollbackAsync(CancellationToken.None);

        Assert.Equal(_wb.ToString(), setting);
        Assert.Equal(0, visible); // A's committed row is invisible under B (RLS)
    }

    private async Task<Result<Guid>> SendThroughAsync(MessagingHarness harness, string name, string key, CancellationToken cancellationToken)
    {
        await using var scope = harness.Api.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .SendAsync(new CreateParent(_wa, name, MessagingHarness.Key(key, name)), cancellationToken);
    }
}
