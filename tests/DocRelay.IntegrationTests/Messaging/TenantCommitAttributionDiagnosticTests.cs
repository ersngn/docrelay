// DIAGNOSTIC ONLY (branch diagnostic/p1-d-tenant-commit-attribution; owner-authorized P1-D.1 investigation). Never
// merged or cherry-picked into PR #28. It characterizes the MERGED tenant executor (main bdd83a8) without changing it:
// the executor's internal generation flags (EndedByServer, Committed, Failed) are READ through the existing internal
// getter (InternalsVisibleTo), never set. Each scenario builds its report first, then fails on purpose with
// "DIAG-REPORT …" (the existing CI shows output only for failing tests), or with "SAFETY-VIOLATION …" if a safety
// invariant (never success for a failed commit; nothing committed when not applied) was broken. Synthetic data only;
// the real runtime role; an isolated database; a pool of one; every wait bounded and below the 30 s command timeout.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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

    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantCommitAttributionDiagnosticTests));
        await using var seed = MessagingHarness.Create(db);
        await seed.SeedWorkspaceAsync(_wa);
        await AdminExecAsync("""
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
            """);
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();

    // ---- infrastructure ------------------------------------------------------------------------------------------------

    private async Task AdminExecAsync(string sql)
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL
        await using var command = new NpgsqlCommand(sql, admin);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<long> Rows(string name)
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var q = new NpgsqlCommand("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", admin);
        q.Parameters.Add(new NpgsqlParameter { Value = name });
        return (long)(await q.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Keeps only the executor's cleanup (41002) and abandonment (41003) events: step and type, no detail.</summary>
    private sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Lines);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id is 41002 or 41003)
                {
                    lines.Enqueue($"{eventId.Id}:{formatter(state, exception)}");
                }
            }
        }
    }

    private sealed class Env(MessagingHarness harness, LogCapture logs) : IAsyncDisposable
    {
        public MessagingHarness Harness { get; } = harness;

        public LogCapture Logs { get; } = logs;

        public ValueTask DisposeAsync() => Harness.DisposeAsync();
    }

    private Env NewEnv(Action<NpgsqlConnectionStringBuilder>? runtime = null)
    {
        var logs = new LogCapture();
        var harness = MessagingHarness.Create(db, runtime: csb =>
        {
            csb.MaxPoolSize = 1;
            runtime?.Invoke(csb);
        }, configureApi: s => s.AddLogging(b => b.AddProvider(logs)));
        return new Env(harness, logs);
    }

    private sealed record Run(AsyncServiceScope Scope, TenantUnitOfWork Executor, ProbeDbContext Probe) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start(Env env)
    {
        var scope = env.Harness.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        return new Run(scope, (TenantUnitOfWork)scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>(),
            scope.ServiceProvider.GetRequiredService<ProbeDbContext>());
    }

    /// <summary>What one scenario observed (all sanitized: states, types, constant command texts, counts).</summary>
    private sealed class Observed
    {
        public ConcurrentQueue<string> Notices { get; } = new();

        public TenantTransaction? Generation { get; set; }

        public string Flags => Generation is null
            ? "generation=not-captured"
            : $"EndedByServer={Generation.EndedByServer} Committed={Generation.Committed} Failed={Generation.Failed}";
    }

    /// <summary>The scenario's work: a tenant write through the joined probe context; it captures the executor's live
    /// generation (read-only) and listens to server notices on the executor's shared connection.</summary>
    private static async Task WriteAsync(Run x, Guid workspace, string name, Observed o, CancellationToken ct)
    {
        await x.Probe.ExecuteInTenantTransactionAsync(async c =>
        {
            o.Generation = x.Executor.Current;
            ((NpgsqlConnection)x.Probe.Database.GetDbConnection()).Notice += (_, e) => o.Notices.Enqueue($"{e.Notice.Severity}/{e.Notice.SqlState}");
            x.Probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = workspace, Name = name });
            await x.Probe.SaveChangesAsync(c);
        }, ct);
    }

    private static string Describe(Exception? error) => error switch
    {
        null => "none",
        PostgresException p =>
            $"PostgresException(severity={p.Severity} sqlstate={p.SqlState} batchCommand={(p.BatchCommand is null ? "null" : $"'{p.BatchCommand.CommandText}'")})",
        _ => $"{error.GetType().Name}(inner={Describe(error.InnerException)})",
    };

    private static string RefusalKind(Exception? error) => error?.Message switch
    {
        { } m when m.Contains("rolled back, not committed", StringComparison.Ordinal) => "confirmed-rollback",
        { } m when m.Contains("rollback is pending", StringComparison.Ordinal) => "rollback-pending",
        { } m when m.Contains("could not be confirmed", StringComparison.Ordinal) => "rollback-unconfirmed",
        _ => "not-a-refusal",
    };

    /// <summary>The same scope runs a joined transaction afterwards (contexts reset and usable).</summary>
    private static async Task<string> SameScopeAsync(Run x)
    {
        try
        {
            var count = await x.Executor.ExecuteAsync(async ct =>
                TransactionOutcome.Rollback(await x.Probe.ExecuteInTenantTransactionAsync(c => x.Probe.Parents.CountAsync(c), ct)), Ct)
                .WaitAsync(TimeSpan.FromSeconds(20), Ct);
            return $"same-scope=ok(count={count})";
        }
        catch (Exception e)
        {
            return $"same-scope=FAILED({Describe(e)})";
        }
    }

    /// <summary>A new DI scope (pool of one) gets the physical connection and commits (pool recovered).</summary>
    private async Task<string> NextScopeAsync(Env env, string name)
    {
        await using var next = Start(env);
        try
        {
            var value = await next.Executor.ExecuteAsync(async ct =>
            {
                await WriteAsync(next, _wa, name, new Observed(), ct);
                return TransactionOutcome.Commit(7);
            }, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
            return $"next-scope=ok(value={value} rows={await Rows(name)})";
        }
        catch (Exception e)
        {
            return $"next-scope=FAILED({Describe(e)})";
        }
    }

    private static void Report(string scenario, string report, bool safe)
    {
        if (!safe)
        {
            Assert.Fail($"SAFETY-VIOLATION {scenario} {report}");
        }

        Assert.Fail($"DIAG-REPORT {scenario} {report}");
    }

    /// <summary>An admin connection holding the advisory lock that blocks COMMIT inside the deferred trigger.</summary>
    private async Task<NpgsqlConnection> LockAsync()
    {
        var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var take = new NpgsqlCommand($"SELECT pg_advisory_lock({CommitLock})", admin);
        await take.ExecuteNonQueryAsync(Ct);
        return admin;
    }

    /// <summary>The pid of the backend waiting inside COMMIT (exact query text, lock wait), or null after 20 s.</summary>
    private static async Task<int?> WaitInCommitAsync(NpgsqlConnection admin, Func<bool> operationEnded)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !operationEnded())
        {
            await using var q = new NpgsqlCommand("""
                SELECT a.pid FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid
                WHERE l.locktype = 'advisory' AND NOT l.granted AND a.datname = current_database() AND a.query = 'COMMIT'
                LIMIT 1
                """, admin);
            if (await q.ExecuteScalarAsync(Ct) is int pid)
            {
                return pid;
            }

            await Task.Delay(20, Ct);
        }

        return null;
    }

    private static async Task ReleaseAsync(NpgsqlConnection admin)
    {
        await using var release = new NpgsqlCommand($"SELECT pg_advisory_unlock({CommitLock})", admin);
        await release.ExecuteNonQueryAsync(CancellationToken.None);
    }

    // ---- TC-00: calibration of the rollback-attempt signals (raw Npgsql, same batch shape) ------------------------------

    /// <summary>What does Npgsql 10.0.4 do when RollbackAsync is called after a pipelined SELECT 1; COMMIT whose COMMIT
    /// the server rejected? (Calibrates the 41002 and 25P01 signals used below.)</summary>
    [Fact]
    public async Task TC00_calibration_rollback_after_a_rejected_commit()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        var notices = new ConcurrentQueue<string>();
        connection.Notice += (_, e) => notices.Enqueue($"{e.Notice.Severity}/{e.Notice.SqlState}");
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ($1, $2, 'diag-commit-fail-tc00')", connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            insert.Parameters.Add(new NpgsqlParameter { Value = _wa });
            await insert.ExecuteNonQueryAsync(Ct);
        }

        var commit = new NpgsqlBatchCommand("COMMIT");
        var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { new NpgsqlBatchCommand("SELECT 1"), commit } };
        var batchError = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
        var attributedToCommit = batchError is PostgresException pe && ReferenceEquals(pe.BatchCommand, commit);
        await batch.DisposeAsync();
        var rollbackError = await Record.ExceptionAsync(() => transaction.RollbackAsync(CancellationToken.None));
        Report("TC-00", $"batch={Describe(batchError)} referenceEqualsCommit={attributedToCommit} rollback={Describe(rollbackError)} " +
            $"rollback-message-says-completed={rollbackError?.Message.Contains("completed", StringComparison.OrdinalIgnoreCase)} " +
            $"notices=[{string.Join("|", notices)}] rows={await Rows("diag-commit-fail-tc00")}", safe: true);
    }

    // ---- TC-01 .. TC-04 ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TC01_successful_commit()
    {
        await using var env = NewEnv();
        await using var x = Start(env);
        var o = new Observed();
        object? value = null;
        var error = await Record.ExceptionAsync(async () => value = await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x, _wa, "diag-tc01", o, ct);
            return TransactionOutcome.Commit(1);
        }, Ct));
        var cleanup = string.Join("|", env.Logs.Lines);
        var notices = string.Join("|", o.Notices);
        var rows = await Rows("diag-tc01");
        var report = $"value={value ?? "none"} error={Describe(error)} {o.Flags} rows={rows} events=[{cleanup}] notices=[{notices}] " +
            $"{await SameScopeAsync(x)} {await NextScopeAsync(env, "diag-tc01-next")}";
        Report("TC-01", report, safe: true);
    }

    [Fact]
    public async Task TC02_server_rejected_commit()
    {
        await using var env = NewEnv();
        await using var x = Start(env);
        var o = new Observed();
        object? value = null;
        var error = await Record.ExceptionAsync(async () => value = await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x, _wa, "diag-commit-fail-tc02", o, ct);
            return TransactionOutcome.Commit(1);
        }, Ct));
        var cleanup = string.Join("|", env.Logs.Lines);
        var notices = string.Join("|", o.Notices);
        var rows = await Rows("diag-commit-fail-tc02");
        var report = $"value={value ?? "none"} error={Describe(error)} {o.Flags} rows={rows} events=[{cleanup}] notices=[{notices}] " +
            $"{await SameScopeAsync(x)} {await NextScopeAsync(env, "diag-tc02-next")}";
        Report("TC-02", report, safe: value is null && rows == 0);
    }

    [Fact]
    public async Task TC03_previously_aborted_transaction()
    {
        await using var env = NewEnv();
        await using var x = Start(env);
        var o = new Observed();
        object? value = null;
        var error = await Record.ExceptionAsync(async () => value = await x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x, _wa, "diag-tc03", o, ct);
            try
            {
                await x.Probe.ExecuteInTenantTransactionAsync(c =>
                    x.Probe.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(c), ct);
            }
            catch (Exception)
            {
                // Swallowed: PostgreSQL aborted the transaction mid-stream.
            }

            return TransactionOutcome.Commit(1);
        }, Ct));
        var cleanup = string.Join("|", env.Logs.Lines);
        var notices = string.Join("|", o.Notices);
        var rows = await Rows("diag-tc03");
        var report = $"value={value ?? "none"} error={Describe(error)} refusal={RefusalKind(error)} {o.Flags} rows={rows} events=[{cleanup}] " +
            $"notices=[{notices}] {await SameScopeAsync(x)} {await NextScopeAsync(env, "diag-tc03-next")}";
        Report("TC-03", report, safe: value is null && rows == 0);
    }

    [Fact]
    public async Task TC04_server_termination_during_commit()
    {
        await using var env = NewEnv();
        await using var x = Start(env);
        var o = new Observed();
        Task<int>? running = null;
        NpgsqlConnection? admin = null;
        var harness = "ok";
        bool? terminated = null;
        var gone = false;
        try
        {
            admin = await LockAsync();
            running = Task.Run(() => x.Executor.ExecuteAsync(async ct =>
            {
                await WriteAsync(x, _wa, "diag-commit-wait-tc04", o, ct);
                return TransactionOutcome.Commit(1);
            }, CancellationToken.None), CancellationToken.None);
            var pid = await WaitInCommitAsync(admin, () => running.IsCompleted)
                ?? throw new InvalidOperationException("HARNESS: the runtime backend never waited inside COMMIT");
            await using (var kill = new NpgsqlCommand("SELECT pg_terminate_backend($1, 5000)", admin))
            {
                kill.Parameters.Add(new NpgsqlParameter { Value = pid });
                terminated = (bool)(await kill.ExecuteScalarAsync(Ct))!;
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!gone && DateTime.UtcNow < deadline)
            {
                await using var q = new NpgsqlCommand("SELECT count(*) = 0 FROM pg_stat_activity WHERE pid = $1", admin);
                q.Parameters.Add(new NpgsqlParameter { Value = pid });
                gone = (bool)(await q.ExecuteScalarAsync(Ct))!;
                if (!gone)
                {
                    await Task.Delay(20, Ct);
                }
            }

            if (terminated != true || !gone)
            {
                harness = "HARNESS: termination not confirmed before the lock release";
            }
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("HARNESS:", StringComparison.Ordinal))
        {
            harness = e.Message;
        }
        finally
        {
            if (admin is not null)
            {
                await ReleaseAsync(admin); // only after the backend is gone (or the harness failed)
                await admin.DisposeAsync();
            }
        }

        object? value = null;
        var error = running is null ? null : await Record.ExceptionAsync(async () => value = await running.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        var cleanup = string.Join("|", env.Logs.Lines);
        var notices = string.Join("|", o.Notices);
        var rows = await Rows("diag-commit-wait-tc04");
        var report = $"harness={harness} terminated={terminated} backend-gone-before-release={gone} value={value ?? "none"} error={Describe(error)} " +
            $"{o.Flags} rows={rows} events=[{cleanup}] notices=[{notices}] {await SameScopeAsync(x)} {await NextScopeAsync(env, "diag-tc04-next")}";
        Report("TC-04", report, safe: harness != "ok" || (value is null && rows == 0));
    }

    // ---- TC-05: ambiguous outcome, COMMIT applied but its acknowledgement lost (transport, no server error) -------------

    /// <summary>A byte-transparent loopback TCP relay used only by this test (configuration: the runtime host and port
    /// point at it). It can stop forwarding server-to-client bytes and reset the client sockets.</summary>
    private sealed class Relay : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<Pair> _pairs = new();
        private readonly string _host;
        private readonly int _port;

        public Relay(string host, int port)
        {
            _host = host;
            _port = port;
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public long DiscardedServerBytes => _pairs.Sum(static p => Interlocked.Read(ref p.Discarded));

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception)
                {
                    return;
                }

                var server = new TcpClient();
                try
                {
                    await server.ConnectAsync(_host, _port);
                }
                catch (Exception)
                {
                    client.Close(); // the client sees a closed connection; the accept loop keeps running
                    server.Dispose();
                    continue;
                }

                var pair = new Pair(client, server);
                _pairs.Enqueue(pair);
                _ = pair.PumpAsync();
            }
        }

        /// <summary>Existing connections stop delivering server bytes to the client (discarded); new ones are unaffected.</summary>
        public void BlackholeServerToClient()
        {
            foreach (var pair in _pairs)
            {
                pair.Blackhole = true;
            }
        }

        public void ResetBlackholedClients()
        {
            foreach (var pair in _pairs.Where(static p => p.Blackhole))
            {
                pair.Reset();
            }
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            foreach (var pair in _pairs)
            {
                pair.Reset();
            }

            return ValueTask.CompletedTask;
        }

        private sealed class Pair(TcpClient client, TcpClient server)
        {
            public volatile bool Blackhole;
            public long Discarded;

            public Task PumpAsync() => Task.WhenAll(CopyAsync(client.GetStream(), server.GetStream(), toClient: false),
                CopyAsync(server.GetStream(), client.GetStream(), toClient: true));

            private async Task CopyAsync(NetworkStream from, NetworkStream to, bool toClient)
            {
                var buffer = new byte[16 * 1024];
                try
                {
                    while (true)
                    {
                        var read = await from.ReadAsync(buffer);
                        if (read == 0)
                        {
                            return;
                        }

                        if (toClient && Blackhole)
                        {
                            Interlocked.Add(ref Discarded, read);
                            continue;
                        }

                        await to.WriteAsync(buffer.AsMemory(0, read));
                    }
                }
                catch (Exception)
                {
                    // A reset or closed side ends the pump.
                }
            }

            public void Reset()
            {
                try
                {
                    client.Client.LingerState = new LingerOption(true, 0); // RST, not FIN
                    client.Close();
                }
                catch (Exception)
                {
                    // Already closed.
                }

                try
                {
                    server.Close();
                }
                catch (Exception)
                {
                    // Already closed.
                }
            }
        }
    }

    [Fact]
    public async Task TC05_commit_applied_but_acknowledgement_lost()
    {
        var target = new NpgsqlConnectionStringBuilder(db.RuntimeConnectionString);
        await using var relay = new Relay(target.Host!, target.Port);
        await using var env = NewEnv(csb =>
        {
            csb.Host = "127.0.0.1";
            csb.Port = relay.Port;
        });
        await using var x = Start(env);
        var o = new Observed();
        Task<int>? running = null;
        NpgsqlConnection? admin = null;
        var harness = "ok";
        long rowsBeforeReset = -1;
        long discarded = 0;
        var released = false;
        try
        {
            admin = await LockAsync();
            running = Task.Run(() => x.Executor.ExecuteAsync(async ct =>
            {
                await WriteAsync(x, _wa, "diag-commit-wait-tc05", o, ct);
                return TransactionOutcome.Commit(1);
            }, CancellationToken.None), CancellationToken.None);
            _ = await WaitInCommitAsync(admin, () => running.IsCompleted)
                ?? throw new InvalidOperationException("HARNESS: the runtime backend never waited inside COMMIT");
            relay.BlackholeServerToClient(); // the client never receives the COMMIT's answer
            await ReleaseAsync(admin); // the server finishes the COMMIT
            released = true;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((rowsBeforeReset = await Rows("diag-commit-wait-tc05")) == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, Ct);
            }

            var bytesDeadline = DateTime.UtcNow.AddSeconds(2);
            while (relay.DiscardedServerBytes == 0 && DateTime.UtcNow < bytesDeadline)
            {
                await Task.Delay(20, Ct);
            }

            discarded = relay.DiscardedServerBytes;
            if (rowsBeforeReset == 0)
            {
                harness = "HARNESS: the COMMIT was not visible on the server before the reset";
            }

            relay.ResetBlackholedClients(); // the transport fails without any server error
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("HARNESS:", StringComparison.Ordinal))
        {
            harness = e.Message;
        }
        finally
        {
            if (admin is not null)
            {
                if (!released)
                {
                    await ReleaseAsync(admin);
                }

                await admin.DisposeAsync();
            }
        }

        object? value = null;
        var error = running is null ? null : await Record.ExceptionAsync(async () => value = await running.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        var cleanup = string.Join("|", env.Logs.Lines);
        var rows = await Rows("diag-commit-wait-tc05");
        var report = $"harness={harness} committed-on-server-before-reset={rowsBeforeReset} discarded-server-bytes={discarded} value={value ?? "none"} " +
            $"error={Describe(error)} {o.Flags} rows-after={rows} events=[{cleanup}] {await NextScopeAsync(env, "diag-tc05-next")}";
        // Applied but unacknowledged: the caller must not be told success it cannot know; a reported failure is the
        // accepted ambiguous semantics (I5). Success would only be safe if the acknowledgement had arrived.
        Report("TC-05", report, safe: harness != "ok" || value is null);
    }

    // ---- TC-06: a COMMIT running longer than the command timeout -------------------------------------------------------

    [Fact]
    public async Task TC06_commit_longer_than_the_command_timeout()
    {
        await using var env = NewEnv(csb => csb.CommandTimeout = 2);
        await using var x = Start(env);
        var o = new Observed();
        Task<int>? running = null;
        NpgsqlConnection? admin = null;
        var harness = "ok";
        object? value = null;
        Exception? error = null;
        try
        {
            admin = await LockAsync();
            running = Task.Run(() => x.Executor.ExecuteAsync(async ct =>
            {
                await WriteAsync(x, _wa, "diag-commit-wait-tc06", o, ct);
                return TransactionOutcome.Commit(1);
            }, CancellationToken.None), CancellationToken.None);
            _ = await WaitInCommitAsync(admin, () => running.IsCompleted)
                ?? throw new InvalidOperationException("HARNESS: the runtime backend never waited inside COMMIT");
            error = await Record.ExceptionAsync(async () => value = await running!.WaitAsync(TimeSpan.FromSeconds(15), Ct)); // lock still held
            if (!running.IsCompleted)
            {
                harness = "HARNESS: the operation did not end while the lock was held (no command timeout observed)";
            }
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("HARNESS:", StringComparison.Ordinal))
        {
            harness = e.Message;
        }
        finally
        {
            if (admin is not null)
            {
                await ReleaseAsync(admin);
                await admin.DisposeAsync();
            }
        }

        if (running is not null && harness != "ok")
        {
            error = await Record.ExceptionAsync(async () => value = await running.WaitAsync(TimeSpan.FromSeconds(20), Ct)); // after the release
        }

        await Task.Delay(500, Ct);
        var cleanup = string.Join("|", env.Logs.Lines);
        var notices = string.Join("|", o.Notices);
        var rows = await Rows("diag-commit-wait-tc06");
        var report = $"harness={harness} value={value ?? "none"} error={Describe(error)} {o.Flags} rows-after-release={rows} events=[{cleanup}] " +
            $"notices=[{notices}] {await SameScopeAsync(x)} {await NextScopeAsync(env, "diag-tc06-next")}";
        // Unsafe only if success was reported for a commit that did not apply; a failure with rows=1 is the accepted
        // ambiguous outcome (as in TC-05).
        Report("TC-06", report, safe: harness != "ok" || !(value is not null && rows == 0));
    }
}
