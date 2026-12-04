// DIAGNOSTIC ONLY (branch diagnostic/p1-d-tenant-commit-attribution; owner-authorized P1-D.1 investigation). Never
// merged or cherry-picked into PR #28. It characterizes the MERGED tenant executor (main bdd83a8) without changing it.
// Every scenario first asserts its safety invariants (a violation fails with its own message), then ends with a
// deliberate Assert.Fail("DIAG-REPORT …") carrying sanitized observations, because the existing CI shows test output
// only for failing tests. Synthetic data only; the real runtime role; an isolated database with a pool of one.
using System.Collections.Concurrent;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

[Collection(RegistryDdlCollection.Name)]
public sealed class TenantCommitAttributionDiagnosticTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const long CommitLock = 626262;
    private const int CleanupEventId = 41002;

    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly LogCapture _logs = new();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantCommitAttributionDiagnosticTests));
        _h = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1, configureApi: s => s.AddLogging(b => b.AddProvider(_logs)));
        await _h.SeedWorkspaceAsync(_wa);
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var ddl = new NpgsqlCommand("""
            CREATE FUNCTION tenancy_probe.diag_commit_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.name LIKE 'diag-commit-wait%' THEN
                PERFORM pg_advisory_lock(626262);
                PERFORM pg_advisory_unlock(626262);
              ELSIF NEW.name LIKE 'diag-commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure';
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER diag_commit_hook AFTER INSERT ON tenancy_probe.parents
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.diag_commit_hook();
            """, admin);
        await ddl.ExecuteNonQueryAsync(Ct);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    /// <summary>Captures log lines (event id, message) of the API host; the cleanup event 41002 carries step and type only.</summary>
    private sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<(int EventId, string Message)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Lines);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<(int, string)> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue((eventId.Id, formatter(state, exception)));
        }
    }

    private sealed record Run(AsyncServiceScope Scope, ITenantUnitOfWork Executor, ProbeDbContext Probe) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start()
    {
        var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        return new Run(scope, scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>(), scope.ServiceProvider.GetRequiredService<ProbeDbContext>());
    }

    private Task<long> Rows(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    /// <summary>The work of every scenario: a tenant write through the joined probe context, and a notice listener on the
    /// executor's shared connection (a ROLLBACK sent outside a transaction answers with notice 25P01).</summary>
    private static async Task WriteAsync(ProbeDbContext probe, Guid workspace, string name, ConcurrentQueue<string> notices, CancellationToken ct)
    {
        await probe.ExecuteInTenantTransactionAsync(async c =>
        {
            ((NpgsqlConnection)probe.Database.GetDbConnection()).Notice += (_, e) => notices.Enqueue($"{e.Notice.SqlState}:{e.Notice.MessageText}");
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = workspace, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);
    }

    private List<string> CleanupSince(int before) =>
        _logs.Lines.Skip(before).Where(static l => l.EventId == CleanupEventId).Select(static l => l.Message).ToList();

    private static string Describe(Exception? error) => error switch
    {
        null => "none",
        PostgresException p =>
            $"PostgresException sqlstate={p.SqlState} batchCommand={(p.BatchCommand is null ? "null" : $"'{p.BatchCommand.CommandText}'")}",
        _ => $"{error.GetType().Name} inner={Describe(error.InnerException)}",
    };

    /// <summary>A new DI scope (pool of one) gets the physical connection and commits: the pool and contexts recovered.</summary>
    private async Task<string> NextScopeAsync(string name)
    {
        await using var next = Start();
        var notices = new ConcurrentQueue<string>();
        try
        {
            var value = await next.Executor.ExecuteAsync(async ct =>
            {
                await WriteAsync(next.Probe, _wa, name, notices, ct);
                return TransactionOutcome.Commit(7);
            }, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            return $"next-scope value={value} rows={await Rows(name)}";
        }
        catch (Exception e)
        {
            return $"next-scope FAILED {Describe(e)}";
        }
    }

    /// <summary>TC-01: a successful COMMIT (positive control).</summary>
    [Fact]
    public async Task TC01_successful_commit()
    {
        var before = _logs.Lines.Count;
        var notices = new ConcurrentQueue<string>();
        await using var x = Start();

        var value = await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, _wa, "diag-tc01", notices, ct);
            return TransactionOutcome.Commit(1);
        }, Ct);

        Assert.Equal(1, value);
        Assert.Equal(1L, await Rows("diag-tc01"));
        var sameScope = await x.Executor.ExecuteAsync(async ct => TransactionOutcome.Rollback(await x.Probe.Parents.CountAsync(ct)), Ct);
        var next = await NextScopeAsync("diag-tc01-next");
        Assert.Fail($"DIAG-REPORT TC-01 value={value} rows={await Rows("diag-tc01")} cleanup41002=[{string.Join("|", CleanupSince(before))}] " +
            $"notices=[{string.Join("|", notices)}] same-scope-next-transaction-count={sameScope} {next}");
    }

    /// <summary>TC-02: a COMMIT the server rejects (deferred trigger raising inside COMMIT).</summary>
    [Fact]
    public async Task TC02_server_rejected_commit()
    {
        var before = _logs.Lines.Count;
        var notices = new ConcurrentQueue<string>();
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, _wa, "diag-commit-fail-tc02", notices, ct);
            return TransactionOutcome.Commit(1);
        }, Ct));

        Assert.NotNull(error); // never success
        Assert.Equal(0L, await Rows("diag-commit-fail-tc02")); // nothing committed
        var sameScope = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct => TransactionOutcome.Rollback(await x.Probe.Parents.CountAsync(ct)), Ct));
        var next = await NextScopeAsync("diag-tc02-next");
        Assert.Fail($"DIAG-REPORT TC-02 error={Describe(error)} rows=0 cleanup41002=[{string.Join("|", CleanupSince(before))}] " +
            $"notices=[{string.Join("|", notices)}] same-scope-next-transaction={(sameScope is null ? "ok" : Describe(sameScope))} {next}");
    }

    /// <summary>TC-03: a transaction PostgreSQL aborted before COMMIT (a swallowed mid-stream reader failure).</summary>
    [Fact]
    public async Task TC03_previously_aborted_transaction()
    {
        var before = _logs.Lines.Count;
        var notices = new ConcurrentQueue<string>();
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, _wa, "diag-tc03", notices, ct);
            try
            {
                await x.Probe.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            }
            catch (Exception)
            {
                // Swallowed: PostgreSQL aborted the transaction.
            }

            return TransactionOutcome.Commit(1);
        }, Ct));

        var refused = Assert.IsType<InvalidOperationException>(error); // never success
        Assert.Equal(0L, await Rows("diag-tc03"));
        var next = await NextScopeAsync("diag-tc03-next");
        Assert.Fail($"DIAG-REPORT TC-03 error={Describe(error)} message-says-rolled-back={refused.Message.Contains("rolled back, not committed", StringComparison.Ordinal)} " +
            $"rows=0 cleanup41002=[{string.Join("|", CleanupSince(before))}] notices=[{string.Join("|", notices)}] {next}");
    }

    /// <summary>TC-04: the backend is terminated by the server (pg_terminate_backend) while it executes COMMIT.</summary>
    [Fact]
    public async Task TC04_server_termination_during_commit()
    {
        var before = _logs.Lines.Count;
        var notices = new ConcurrentQueue<string>();
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand($"SELECT pg_advisory_lock({CommitLock})", admin))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        await using var x = Start();
        var running = Task.Run(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, _wa, "diag-commit-wait-tc04", notices, ct);
            return TransactionOutcome.Commit(1);
        }, CancellationToken.None), CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using var q = new NpgsqlCommand("""
                SELECT count(*) > 0 FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid
                WHERE l.locktype = 'advisory' AND NOT l.granted AND a.datname = current_database() AND a.query ILIKE '%COMMIT%'
                """, admin);
            if ((bool)(await q.ExecuteScalarAsync(Ct))!)
            {
                break;
            }

            Assert.True(DateTime.UtcNow < deadline, "the backend never waited inside COMMIT");
            Assert.False(running.IsCompleted, "the operation ended before COMMIT");
            await Task.Delay(20, Ct);
        }

        long terminated;
        await using (var kill = new NpgsqlCommand("""
            SELECT count(pg_terminate_backend(a.pid)) FROM pg_stat_activity a
            WHERE a.datname = current_database() AND a.wait_event_type = 'Lock' AND a.query ILIKE '%COMMIT%'
            """, admin))
        {
            terminated = (long)(await kill.ExecuteScalarAsync(Ct))!;
        }

        await Task.Delay(300, Ct);
        await using (var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({CommitLock})", admin))
        {
            await release.ExecuteNonQueryAsync(Ct);
        }

        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.NotNull(error); // never success
        Assert.Equal(0L, await Rows("diag-commit-wait-tc04")); // terminated before COMMIT completed: not committed
        var next = await NextScopeAsync("diag-tc04-next");
        Assert.Fail($"DIAG-REPORT TC-04 terminated={terminated} error={Describe(error)} rows=0 cleanup41002=[{string.Join("|", CleanupSince(before))}] " +
            $"notices=[{string.Join("|", notices)}] {next}");
    }
}
