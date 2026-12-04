using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D §7 (inverts the P1-E §7 characterization <c>KnownRisk-P1D</c>): a tenant transaction in which a database command
/// failed or was cancelled is never reported as committed, on real PostgreSQL with the real runtime role. PostgreSQL
/// aborts such a transaction, and its COMMIT silently rolls back; the executor refuses (rolls back and throws) instead.
/// Two independent layers are proven: failures seen by EF command interception are recorded and refuse the commit before
/// it is sent, and the commit itself is verified (a pipelined probe that fails on an aborted transaction), which also
/// covers failures interception never sees (a reader failing mid-stream) and a transaction ended behind the executor.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantAbortedTransactionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantAbortedTransactionTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private AsyncServiceScope Scope()
    {
        var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        return scope;
    }

    private ProbeParent Parent(string name) => new() { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = name };

    private static async Task SwallowAsync(Func<Task> statement)
    {
        try
        {
            await statement();
        }
        catch (Exception)
        {
            // Deliberately wrong work: it hides a database failure and still asks for a commit.
        }
    }

    [Fact]
    public async Task Idempotent_commands_are_protected_by_the_receipt_write()
    {
        _h.Faults.SwallowDatabaseError = true;
        await using var scope = _h.Api.CreateAsyncScope();
        await Assert.ThrowsAnyAsync<Exception>(() => scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .SendAsync(new CreateParent(_wa, "swallowed", MessagingHarness.Key("k-p1e-7-000000001", "swallowed")), Ct));
        _h.Faults.SwallowDatabaseError = false;

        Assert.Equal(0L, await Parents("swallowed"));
        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1", _wa));
    }

    [Fact]
    public async Task The_unit_of_work_refuses_to_commit_after_a_swallowed_failed_statement()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await probe.ExecuteInTenantTransactionAsync(async c =>
            {
                probe.Parents.Add(Parent("uow-lost"));
                await probe.SaveChangesAsync(c);
                await SwallowAsync(() => probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c));
            }, ct);
            return TransactionOutcome.Commit(1);
        }, Ct));

        Assert.Contains("aborted", error.Message, StringComparison.Ordinal);
        Assert.Equal(0L, await Parents("uow-lost"));
        Assert.False(uow.IsActive);
    }

    [Fact]
    public async Task A_non_idempotent_pipeline_command_whose_handler_swallows_a_failure_is_not_reported_as_committed()
    {
        await using var scope = Scope();
        var behavior = new TransactionBehavior<CreateParent, Guid>(
            scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>(), scope.ServiceProvider.GetRequiredService<IWorkspaceScope>());
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var id = Guid.CreateVersion7();

        await Assert.ThrowsAsync<InvalidOperationException>(() => behavior.HandleAsync(
            new CreateParent(_wa, "pipeline-lost", MessagingHarness.Key("k-p1d-pipeline-0001", "pipeline-lost")),
            async ct =>
            {
                await probe.ExecuteInTenantTransactionAsync(async c =>
                {
                    probe.Parents.Add(new ProbeParent { Id = id, WorkspaceId = _wa, Name = "pipeline-lost" });
                    await probe.SaveChangesAsync(c);
                    await SwallowAsync(() => probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c));
                }, ct);
                return Result<Guid>.Success(id);
            }, Ct));

        Assert.Equal(0L, await Parents("pipeline-lost"));
    }

    [Fact]
    public async Task The_standalone_transaction_refuses_to_commit_after_a_swallowed_failed_statement()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("standalone-lost"));
            await probe.SaveChangesAsync(ct);
            await SwallowAsync(() => probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", ct));
            return "committed";
        }, Ct));

        Assert.Equal(0L, await Parents("standalone-lost"));
    }

    /// <summary>No automatic savepoint makes a failed SaveChanges recoverable: the earlier flush never commits alone.</summary>
    [Fact]
    public async Task A_swallowed_SaveChanges_failure_never_commits_the_earlier_flush()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var duplicate = Parent("save-dup");

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("save-first"));
            probe.Parents.Add(duplicate);
            await probe.SaveChangesAsync(ct);
            probe.ChangeTracker.Clear();
            probe.Parents.Add(new ProbeParent { Id = duplicate.Id, WorkspaceId = _wa, Name = "save-dup-again" }); // primary key violation
            await SwallowAsync(() => probe.SaveChangesAsync(ct));
            probe.ChangeTracker.Clear();
        }, Ct));

        Assert.Equal(0L, await Parents("save-first"));
        Assert.Equal(0L, await Parents("save-dup"));
    }

    [Fact]
    public async Task A_swallowed_cancelled_command_refuses_the_commit()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("cancel-lost"));
            await probe.SaveChangesAsync(ct);
            using var statement = CancellationTokenSource.CreateLinkedTokenSource(ct);
            statement.CancelAfter(TimeSpan.FromMilliseconds(200));
            await SwallowAsync(() => probe.Database.SqlQuery<int>($"SELECT pg_sleep(5)::text::int AS \"Value\"").ToListAsync(statement.Token));
        }, Ct));

        Assert.Equal(0L, await Parents("cancel-lost"));
    }

    /// <summary>
    /// A command cancelled before it reached the server leaves the server-side transaction healthy (a probe would pass),
    /// yet the work saw a failed command: the recorded failure alone refuses the commit (layer 1 of 2).
    /// </summary>
    [Fact]
    public async Task A_command_cancelled_before_reaching_the_server_still_refuses_the_commit()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("cancelled-before-send"));
            await probe.SaveChangesAsync(ct);
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await SwallowAsync(() => probe.Database.ExecuteSqlAsync($"SELECT 1", cancelled.Token));
            Assert.Equal(1, (await probe.Database.SqlQuery<int>($"SELECT 1 AS \"Value\"").ToListAsync(ct)).Single()); // still usable
        }, Ct));

        Assert.Equal(0L, await Parents("cancelled-before-send"));
    }

    /// <summary>A context joining after the failure cannot even apply its scope (25P02); one joined before it cannot make
    /// the transaction committable either.</summary>
    [Fact]
    public async Task A_failure_in_one_context_refuses_a_commit_requested_after_another_context_joined()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await messaging.ExecuteInTenantTransactionAsync(_ => Task.FromResult(0), ct); // enlisted before the failure
            await probe.ExecuteInTenantTransactionAsync(async c =>
            {
                probe.Parents.Add(Parent("two-contexts"));
                await probe.SaveChangesAsync(c);
                await SwallowAsync(() => probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c));
            }, ct);
            await messaging.ExecuteInTenantTransactionAsync(_ => Task.FromResult(0), ct); // already enlisted: no command
            return TransactionOutcome.Commit(true);
        }, Ct));

        Assert.Equal(0L, await Parents("two-contexts"));
    }

    /// <summary>EF command interception never sees a reader that fails mid-stream (measured during the P1-D audit); the
    /// verified commit still refuses.</summary>
    [Fact]
    public async Task A_reader_failing_mid_stream_refuses_the_commit_although_interception_never_saw_it()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("midstream-lost"));
            await probe.SaveChangesAsync(ct);
            await SwallowAsync(() => probe.Database
                .SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct));
        }, Ct));

        Assert.Contains("aborted", error.Message, StringComparison.Ordinal);
        // Refused by the verified commit (layer 2): its probe failed with 25P02, which the executor wraps.
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(0L, await Parents("midstream-lost"));
    }

    /// <summary>
    /// A SaveChanges can fail although no command failed: an UPDATE that affects no row raises a concurrency exception
    /// after the INSERT of the same SaveChanges succeeded. Without savepoints that INSERT is still in the (healthy)
    /// transaction; the recorded SaveChanges failure refuses the commit (P1-D review).
    /// </summary>
    [Fact]
    public async Task A_swallowed_SaveChanges_failure_without_a_failed_command_never_commits_its_executed_statements()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("concurrency-insert"));
            probe.Parents.Attach(Parent("missing-row")).State = EntityState.Modified; // UPDATE … affects 0 rows
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => probe.SaveChangesAsync(ct));
            probe.ChangeTracker.Clear();
            Assert.Equal(1, (await probe.Database.SqlQuery<int>($"SELECT 1 AS \"Value\"").ToListAsync(ct)).Single()); // healthy
        }, Ct));

        Assert.Equal(0L, await Parents("concurrency-insert"));
    }

    /// <summary>A transaction ended behind the executor (here by a raw ROLLBACK) is never reported as committed.</summary>
    [Fact]
    public async Task A_transaction_ended_behind_the_executor_is_not_reported_as_committed()
    {
        await using var scope = Scope();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(Parent("ended-lost"));
            await probe.SaveChangesAsync(ct);
#pragma warning disable EF1002 // constant test statement
            await probe.Database.ExecuteSqlRawAsync("ROLLBACK", ct);
#pragma warning restore EF1002
        }, Ct));

        Assert.Equal(0L, await Parents("ended-lost"));
    }

    [Fact]
    public async Task A_refused_transaction_does_not_leak_its_failure_into_the_next_one_in_the_same_scope()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync(async ct =>
        {
            await probe.ExecuteInTenantTransactionAsync(c => SwallowAsync(() => probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", c)), ct);
            return TransactionOutcome.Commit(0);
        }, Ct));

        var committed = await uow.ExecuteAsync(async ct =>
        {
            await probe.ExecuteInTenantTransactionAsync(async c =>
            {
                probe.Parents.Add(Parent("after-failure"));
                await probe.SaveChangesAsync(c);
            }, ct);
            return TransactionOutcome.Commit("ok");
        }, Ct);

        Assert.Equal("ok", committed);
        Assert.Equal(1L, await Parents("after-failure"));
    }
}
