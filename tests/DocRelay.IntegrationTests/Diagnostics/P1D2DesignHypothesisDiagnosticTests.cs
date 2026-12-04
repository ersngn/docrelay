// DIAGNOSTIC ONLY (branch diagnostic/p1-d2-design-hypotheses; owner-authorized P1-D.2 design experiments, 2026-12-04).
// Never merged or cherry-picked. It changes no production code: it measures what PostgreSQL 17 and Npgsql do for the
// five design-critical hypotheses of docs/evidence/P1-D.2.md §2.14 (DX-02, DX-03, DX-05, DX-06, DX-07), with the real
// runtime roles, synthetic data and an isolated database per test. Each test builds its report first, then FAILS ON
// PURPOSE with "DIAG-REPORT …" (the existing CI shows output only for failing tests). A harness problem is reported in
// the same line ("harness=…"), never hidden. Every wait is bounded.
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Messaging;
using Npgsql;

namespace DocRelay.IntegrationTests.Diagnostics;

/// <summary>Shared helpers: sanitized descriptions (types, states, SQLSTATEs, counts; never values), SQL helpers.</summary>
internal static class Dx
{
    /// <summary>The candidate commit probe: a constant, parameterized expression that fails when the marker differs.</summary>
    public const string ProbeSql = "SELECT 1 / (current_setting('app.docrelay_tx_owner', true) IS NOT DISTINCT FROM $1)::int";

    public const string MarkerStateSql = """
        SELECT CASE WHEN current_setting('app.docrelay_tx_owner', true) IS NULL THEN 'NULL'
                    WHEN current_setting('app.docrelay_tx_owner', true) = '' THEN 'EMPTY' ELSE 'VALUE' END
        """;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string NewMarker() => Guid.NewGuid().ToString("N");

    public static string Describe(Exception? error) => error switch
    {
        null => "none",
        PostgresException p =>
            $"PostgresException(severity={p.Severity} invariant={p.InvariantSeverity} sqlstate={p.SqlState} batchCommand={(p.BatchCommand is null ? "null" : "set")})",
        _ => $"{error.GetType().Name}[{Hint(error)}](inner={Describe(error.InnerException)})",
    };

    public static string Exact(Exception? error) => error switch
    {
        null => "none",
        PostgresException p => $"Npgsql.PostgresException({p.InvariantSeverity}/{p.SqlState})",
        _ => $"{error.GetType().FullName}[{Hint(error)}]",
    };

    private static string Hint(Exception error) => error.Message switch
    {
        { } m when m.Contains("already completed", StringComparison.OrdinalIgnoreCase) => "already-completed",
        { } m when m.Contains("has completed", StringComparison.OrdinalIgnoreCase) => "has-completed",
        { } m when m.Contains("not open", StringComparison.OrdinalIgnoreCase) => "not-open",
        { } m when m.Contains("in progress", StringComparison.OrdinalIgnoreCase) => "in-progress",
        { } m when m.Contains("while reading", StringComparison.OrdinalIgnoreCase) => "while-reading",
        { } m when m.Contains("while writing", StringComparison.OrdinalIgnoreCase) => "while-writing",
        _ => "-",
    };

    public static async Task<int> ExecAsync(NpgsqlConnection connection, string sql, params object[] values)
    {
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteNonQueryAsync(Ct);
    }

    public static async Task<string> TextAsync(NpgsqlConnection connection, string sql, params object[] values)
    {
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var result = await command.ExecuteScalarAsync(Ct);
        return result is null or DBNull ? "NULL" : Convert.ToString(result, CultureInfo.InvariantCulture) ?? "NULL";
    }

    public static async Task<string> TryTextAsync(NpgsqlConnection connection, string sql)
    {
        try
        {
            return await TextAsync(connection, sql);
        }
        catch (Exception e)
        {
            return $"FAILED({Describe(e)})";
        }
    }

    public static async Task<string> AdminTextAsync(string adminConnectionString, string sql, params object[] values)
    {
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync(Ct);
        return await TextAsync(admin, sql, values);
    }

    /// <summary>The executors' commit shape: a probe pipelined before COMMIT (the candidate marker probe when given).</summary>
    public static NpgsqlBatch CommitBatch(NpgsqlConnection connection, NpgsqlTransaction? transaction, string? marker)
    {
        var probe = new NpgsqlBatchCommand(marker is null ? "SELECT 1" : ProbeSql);
        if (marker is not null)
        {
            probe.Parameters.Add(new NpgsqlParameter { Value = marker });
        }

        return new NpgsqlBatch(connection, transaction) { BatchCommands = { probe, new NpgsqlBatchCommand("COMMIT") } };
    }

    /// <summary>The signals the design's classification would read after a failed commit step, in this order: the
    /// connection state, a check without I/O (can a batch be bound to the transaction), the provider's rollback, and
    /// whether the session is usable.</summary>
    public static async Task<string> AfterFailureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        var state = connection.FullState;
        var bind = Record.Exception(() =>
        {
            using var batch = new NpgsqlBatch(connection, transaction);
        });
        var rollback = await Record.ExceptionAsync(() => transaction.RollbackAsync(CancellationToken.None));
        var stateAfterRollback = connection.FullState;
        var usable = stateAfterRollback == ConnectionState.Open ? await TryTextAsync(connection, "SELECT 1") : "not-attempted";
        return $"state-after-failure={state} bind-batch={Exact(bind)} rollback={Exact(rollback)} state-after-rollback={stateAfterRollback} select1={usable}";
    }

    public static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(20, Ct);
        }

        return await condition();
    }

    /// <summary>The pid of the backend waiting inside COMMIT on an advisory lock, or null after 20 s.</summary>
    public static async Task<int?> WaitInCommitAsync(NpgsqlConnection admin, Func<bool> operationEnded)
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

    public static void Report(string id, string harness, IEnumerable<string> parts) =>
        Assert.Fail($"DIAG-REPORT {id} harness={harness} {string.Join(" ", parts)}");
}

/// <summary>A byte-transparent loopback TCP relay used only by these tests (the client's host and port point at it). It
/// can withhold server-to-client bytes on the connections that exist when it is armed (later connections, such as the
/// provider's cancel request, pass through), release them in order, or reset the affected clients.</summary>
internal sealed class DxRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentQueue<Pair> _pairs = new();
    private readonly string _host;
    private readonly int _port;
    private int _accepted;

    public DxRelay(string host, int port)
    {
        _host = host;
        _port = port;
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Accepted => Volatile.Read(ref _accepted);

    public long WithheldBytes => _pairs.Sum(static p => p.Withheld);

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

            Interlocked.Increment(ref _accepted);
            var server = new TcpClient();
            try
            {
                await server.ConnectAsync(_host, _port);
            }
            catch (Exception)
            {
                client.Close();
                server.Dispose();
                continue;
            }

            var pair = new Pair(client, server);
            _pairs.Enqueue(pair);
            _ = pair.PumpAsync();
        }
    }

    /// <summary>Existing connections stop delivering server bytes to the client; the bytes are kept in order.</summary>
    public void WithholdServerToClient()
    {
        foreach (var pair in _pairs)
        {
            pair.Withhold();
        }
    }

    public async Task ReleaseWithheldAsync()
    {
        foreach (var pair in _pairs)
        {
            await pair.ReleaseAsync();
        }
    }

    public void ResetWithheldClients()
    {
        foreach (var pair in _pairs.Where(static p => p.IsWithholding))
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
        private readonly SemaphoreSlim _toClient = new(1, 1);
        private readonly List<byte[]> _kept = [];
        private bool _withholding;
        private bool _serverClosed;
        private long _withheld;

        public long Withheld => Interlocked.Read(ref _withheld);

        public bool IsWithholding => Volatile.Read(ref _withholding);

        public void Withhold() => Volatile.Write(ref _withholding, true);

        public Task PumpAsync() => Task.WhenAll(ClientToServerAsync(), ServerToClientAsync());

        private async Task ClientToServerAsync()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    var read = await client.GetStream().ReadAsync(buffer);
                    if (read == 0)
                    {
                        server.Client.Shutdown(SocketShutdown.Send);
                        return;
                    }

                    await server.GetStream().WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception)
            {
                // A reset or closed side ends the pump.
            }
        }

        private async Task ServerToClientAsync()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    var read = await server.GetStream().ReadAsync(buffer);
                    await _toClient.WaitAsync();
                    try
                    {
                        if (read == 0)
                        {
                            if (_withholding)
                            {
                                _serverClosed = true; // delivered with the release
                            }
                            else
                            {
                                client.Client.Shutdown(SocketShutdown.Send); // the server's close reaches the client
                            }

                            return;
                        }

                        if (_withholding)
                        {
                            _kept.Add(buffer.AsSpan(0, read).ToArray());
                            Interlocked.Add(ref _withheld, read);
                        }
                        else
                        {
                            await client.GetStream().WriteAsync(buffer.AsMemory(0, read));
                        }
                    }
                    finally
                    {
                        _toClient.Release();
                    }
                }
            }
            catch (Exception)
            {
                // A reset or closed side ends the pump.
            }
        }

        public async Task ReleaseAsync()
        {
            await _toClient.WaitAsync();
            try
            {
                Volatile.Write(ref _withholding, false);
                foreach (var chunk in _kept)
                {
                    await client.GetStream().WriteAsync(chunk);
                }

                _kept.Clear();
                if (_serverClosed)
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                }
            }
            catch (Exception)
            {
                // The client side is already gone.
            }
            finally
            {
                _toClient.Release();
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

/// <summary>DX-02, DX-03, DX-05, DX-06 and DX-07 with the tenant runtime role (<c>docrelay_app</c>). The provider-level
/// cases use the executors' own statement shapes on a plain connection of that role, so the connection state can be read
/// right after a failure (the executors do not expose it).</summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class P1D2TenantRoleDiagnosticTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string ScopeSql = "SELECT set_config('app.workspace_id', $1, true)";
    private const string ScopeAndMarkerSql = "SELECT set_config('app.workspace_id', $1, true), set_config('app.docrelay_tx_owner', $2, true)";

    private IsolatedDatabase _db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();

    public async ValueTask InitializeAsync()
    {
        _db = await IsolatedDatabase.CreateAsync(fixture, nameof(P1D2TenantRoleDiagnosticTests));
        await using var seed = MessagingHarness.Create(_db);
        await seed.SeedWorkspaceAsync(_wa);
        await seed.AdminExecAsync("""
            CREATE FUNCTION tenancy_probe.dx_commit_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.name LIKE 'dx-commit-wait%' THEN
                PERFORM pg_advisory_lock(737373);
                PERFORM pg_advisory_unlock(737373);
              ELSIF NEW.name LIKE 'dx-commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure';
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER dx_commit_hook AFTER INSERT ON tenancy_probe.parents
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.dx_commit_hook();
            """);
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    // ---- infrastructure ------------------------------------------------------------------------------------------------

    private NpgsqlConnection Runtime(Action<NpgsqlConnectionStringBuilder>? configure = null)
    {
        var csb = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString) { Pooling = false };
        configure?.Invoke(csb);
        return new NpgsqlConnection(csb.ConnectionString);
    }

    private async Task<long> Rows(string name) => long.Parse(
        await Dx.AdminTextAsync(_db.AdminConnectionString, "SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name), CultureInfo.InvariantCulture);

    private Task<bool> WaitRowsAsync(string name, TimeSpan timeout) => Dx.WaitUntilAsync(async () => await Rows(name) == 1, timeout);

    /// <summary>The scope statement; with a marker it is the candidate "first statement" that also establishes it.</summary>
    private async Task ScopeAsync(NpgsqlConnection connection, string? marker)
    {
        if (marker is null)
        {
            await Dx.ExecAsync(connection, ScopeSql, _wa.ToString("D"));
        }
        else
        {
            await Dx.ExecAsync(connection, ScopeAndMarkerSql, _wa.ToString("D"), marker);
        }
    }

    private async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection, string? marker)
    {
        var transaction = await connection.BeginTransactionAsync(Dx.Ct);
        await ScopeAsync(connection, marker);
        return transaction;
    }

    private Task<int> InsertAsync(NpgsqlConnection connection, string name) => Dx.ExecAsync(
        connection, "INSERT INTO tenancy_probe.parents (id, workspace_id, name) VALUES ($1, $2, $3)", Guid.CreateVersion7(), _wa, name);

    private async Task<NpgsqlConnection> LockAsync()
    {
        var admin = new NpgsqlConnection(_db.AdminConnectionString);
        await admin.OpenAsync(Dx.Ct);
        await Dx.ExecAsync(admin, "SELECT pg_advisory_lock(737373)");
        return admin;
    }

    private static async Task ReleaseAsync(NpgsqlConnection? admin)
    {
        if (admin is null)
        {
            return;
        }

        try
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(737373)", admin);
            await release.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // Closing the connection releases the lock as well.
        }

        await admin.DisposeAsync();
    }

    private static string Harness(Exception e) => $"HARNESS-ERROR:{Dx.Describe(e)}";

    /// <summary>Before the connection is disposed: a batch still running when the test stopped waiting gets 10 s to end
    /// (after the lock release or a reset), so the connection is never used concurrently.</summary>
    private static async Task<string> SettleAsync(Task? running)
    {
        if (running is null || running.IsCompleted)
        {
            _ = running?.Exception;
            return "settled";
        }

        var finished = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None));
        return ReferenceEquals(finished, running)
            ? $"settled-late({Dx.Describe(running.Exception?.GetBaseException())})"
            : "NOT-SETTLED";
    }

    // ---- DX-02: timeouts ------------------------------------------------------------------------------------------------

    /// <summary>A COMMIT held before its commit record, longer than the command timeout: the provider cancels, the server
    /// answers. Which exception, and is the session intact?</summary>
    [Fact]
    public async Task DX02a_timeout_that_the_server_answers()
    {
        var harness = "ok";
        var parts = new List<string>();
        NpgsqlConnection? admin = null;
        Task<int>? running = null;
        var connection = Runtime(static csb => csb.CommandTimeout = 2);
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx-commit-wait-02a");
            admin = await LockAsync();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var watch = Stopwatch.StartNew();
            var started = batch.ExecuteNonQueryAsync(CancellationToken.None);
            running = started;
            var error = await Record.ExceptionAsync(() => started.WaitAsync(TimeSpan.FromSeconds(15), Dx.Ct));
            watch.Stop();
            parts.Add($"error={Dx.Describe(error)} elapsed-ms={watch.ElapsedMilliseconds / 100 * 100} lock-still-held=True");
            parts.Add(started.IsCompleted ? await Dx.AfterFailureAsync(connection, transaction) : "batch-still-running");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await ReleaseAsync(admin);
            parts.Add($"after-lock-release={await SettleAsync(running)}");
            await connection.DisposeAsync();
        }

        await Task.Delay(300, Dx.Ct);
        parts.Add($"rows-after-release={await Rows("dx-commit-wait-02a")}");
        Dx.Report("DX-02a", harness, parts);
    }

    /// <summary>The COMMIT applies, but its answer never reaches the client: the command timeout fires, the cancel
    /// request arrives too late, and nothing arrives within the cancellation wait.</summary>
    [Fact]
    public async Task DX02b_timeout_with_the_answer_withheld_after_an_applied_commit()
    {
        var harness = "ok";
        var parts = new List<string>();
        var target = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString);
        await using var relay = new DxRelay(target.Host!, target.Port);
        var connection = Runtime(csb =>
        {
            csb.Host = "127.0.0.1";
            csb.Port = relay.Port;
            csb.CommandTimeout = 2;
            csb.CancellationTimeout = 2000;
        });
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx02b");
            var acceptedBefore = relay.Accepted;
            relay.WithholdServerToClient();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var watch = Stopwatch.StartNew();
            var running = batch.ExecuteNonQueryAsync(CancellationToken.None);
            var applied = await WaitRowsAsync("dx02b", TimeSpan.FromSeconds(5));
            var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(20), Dx.Ct));
            watch.Stop();
            parts.Add($"applied-on-server-while-withheld={applied} withheld-bytes={relay.WithheldBytes} later-connections={relay.Accepted - acceptedBefore} " +
                $"error={Dx.Describe(error)} elapsed-ms={watch.ElapsedMilliseconds / 100 * 100}");
            parts.Add(running.IsCompleted ? await Dx.AfterFailureAsync(connection, transaction) : "batch-still-running");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx02b")}");
        Dx.Report("DX-02b", harness, parts);
    }

    /// <summary>As DX-02b, but the withheld answer is delivered shortly after the provider sent its cancel request,
    /// inside the cancellation wait.</summary>
    [Fact]
    public async Task DX02c_timeout_with_the_answer_delivered_inside_the_cancellation_wait()
    {
        var harness = "ok";
        var parts = new List<string>();
        var target = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString);
        await using var relay = new DxRelay(target.Host!, target.Port);
        var connection = Runtime(csb =>
        {
            csb.Host = "127.0.0.1";
            csb.Port = relay.Port;
            csb.CommandTimeout = 2;
            csb.CancellationTimeout = 4000;
        });
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx02c");
            var acceptedBefore = relay.Accepted;
            relay.WithholdServerToClient();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var watch = Stopwatch.StartNew();
            var running = batch.ExecuteNonQueryAsync(CancellationToken.None);
            var applied = await WaitRowsAsync("dx02c", TimeSpan.FromSeconds(5));
            var cancelSeen = await Dx.WaitUntilAsync(() => Task.FromResult(relay.Accepted > acceptedBefore), TimeSpan.FromSeconds(10));
            await Task.Delay(300, Dx.Ct);
            await relay.ReleaseWithheldAsync();
            int? result = null;
            var error = await Record.ExceptionAsync(async () => result = await running.WaitAsync(TimeSpan.FromSeconds(20), Dx.Ct));
            watch.Stop();
            parts.Add($"applied-on-server-while-withheld={applied} cancel-connection-seen={cancelSeen} error={Dx.Describe(error)} " +
                $"returned={(result is null ? "nothing" : "a-result")} elapsed-ms={watch.ElapsedMilliseconds / 100 * 100} state-after={connection.FullState}");
            parts.Add($"select1-after={(connection.FullState == ConnectionState.Open ? await Dx.TryTextAsync(connection, "SELECT 1") : "not-attempted")}");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx02c")}");
        Dx.Report("DX-02c", harness, parts);
    }

    // ---- DX-03: the session state after each kind of commit failure ---------------------------------------------------

    [Fact]
    public async Task DX03a_commit_rejected_by_the_server()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime();
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx-commit-fail-03a");
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"error={Dx.Describe(error)}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx-commit-fail-03a")}");
        Dx.Report("DX-03a", harness, parts);
    }

    [Fact]
    public async Task DX03b_backend_terminated_during_a_held_commit()
    {
        var harness = "ok";
        var parts = new List<string>();
        NpgsqlConnection? admin = null;
        Task<int>? running = null;
        var connection = Runtime();
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx-commit-wait-03b");
            admin = await LockAsync();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var started = batch.ExecuteNonQueryAsync(CancellationToken.None);
            running = started;
            var pid = await Dx.WaitInCommitAsync(admin, () => started.IsCompleted);
            var terminated = pid is null ? "backend-never-waited-in-commit" : await Dx.TextAsync(admin, "SELECT pg_terminate_backend($1, 5000)", pid.Value);
            var error = await Record.ExceptionAsync(() => started.WaitAsync(TimeSpan.FromSeconds(15), Dx.Ct));
            parts.Add($"terminated={terminated} error={Dx.Describe(error)}");
            parts.Add(started.IsCompleted ? await Dx.AfterFailureAsync(connection, transaction) : "batch-still-running");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await ReleaseAsync(admin);
            parts.Add($"after-lock-release={await SettleAsync(running)}");
            await connection.DisposeAsync();
        }

        await Task.Delay(300, Dx.Ct);
        parts.Add($"rows-after-release={await Rows("dx-commit-wait-03b")}");
        Dx.Report("DX-03b", harness, parts);
    }

    [Fact]
    public async Task DX03c_connection_reset_after_an_applied_commit()
    {
        var harness = "ok";
        var parts = new List<string>();
        var target = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString);
        await using var relay = new DxRelay(target.Host!, target.Port);
        var connection = Runtime(csb =>
        {
            csb.Host = "127.0.0.1";
            csb.Port = relay.Port;
        });
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx03c");
            relay.WithholdServerToClient();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var running = batch.ExecuteNonQueryAsync(CancellationToken.None);
            var applied = await WaitRowsAsync("dx03c", TimeSpan.FromSeconds(5));
            relay.ResetWithheldClients();
            var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(15), Dx.Ct));
            parts.Add($"applied-on-server-before-reset={applied} withheld-bytes={relay.WithheldBytes} error={Dx.Describe(error)}");
            parts.Add(running.IsCompleted ? await Dx.AfterFailureAsync(connection, transaction) : "batch-still-running");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx03c")}");
        Dx.Report("DX-03c", harness, parts);
    }

    // ---- DX-05: the ownership marker ------------------------------------------------------------------------------------

    /// <summary>A healthy marked commit, no transaction ID before the first write, and what an unset marker reads as on
    /// the same backend afterwards (a pool of one): a transaction that did not establish it must never match a new value.</summary>
    [Fact]
    public async Task DX05a_marker_on_a_healthy_commit_and_on_a_reused_backend()
    {
        var harness = "ok";
        var parts = new List<string>();
        var csb = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString) { Pooling = true, MaxPoolSize = 1 };
        await using var source = NpgsqlDataSource.Create(csb.ConnectionString);
        try
        {
            var first = Dx.NewMarker();
            string pid1;
            await using (var c1 = await source.OpenConnectionAsync(Dx.Ct))
            {
                pid1 = await Dx.TextAsync(c1, "SELECT pg_backend_pid()");
                var fresh = await Dx.TextAsync(c1, Dx.MarkerStateSql);
                var transaction = await BeginAsync(c1, first);
                var inTransaction = await Dx.TextAsync(c1, Dx.MarkerStateSql);
                var noXid = await Dx.TextAsync(c1, "SELECT pg_current_xact_id_if_assigned() IS NULL");
                await InsertAsync(c1, "dx05a-first");
                using var batch = Dx.CommitBatch(c1, transaction, first);
                var commit = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
                var afterCommit = await Dx.TryTextAsync(c1, Dx.MarkerStateSql);
                parts.Add($"fresh-backend-marker={fresh} in-transaction-marker={inTransaction} no-transaction-id-before-first-write={noXid} " +
                    $"healthy-commit-error={Dx.Describe(commit)} same-session-after-commit-marker={afterCommit}");
            }

            await using (var c2 = await source.OpenConnectionAsync(Dx.Ct))
            {
                var pid2 = await Dx.TextAsync(c2, "SELECT pg_backend_pid()");
                var reused = await Dx.TextAsync(c2, Dx.MarkerStateSql);
                var transaction = await BeginAsync(c2, marker: null); // the scope only: this transaction never establishes a marker
                var unsetInTransaction = await Dx.TextAsync(c2, Dx.MarkerStateSql);
                await InsertAsync(c2, "dx05a-second");
                using var batch = Dx.CommitBatch(c2, transaction, Dx.NewMarker());
                var mismatch = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
                parts.Add($"same-backend={pid1 == pid2} reused-backend-marker={reused} unset-in-new-transaction={unsetInTransaction} " +
                    $"probe-with-a-new-value={Dx.Describe(mismatch)}");
                parts.Add(await Dx.AfterFailureAsync(c2, transaction));
            }
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }

        parts.Add($"rows-first={await Rows("dx05a-first")} rows-second={await Rows("dx05a-second")}");
        Dx.Report("DX-05a", harness, parts);
    }

    /// <summary>ROLLBACK then BEGIN behind the transaction, then what a later adoption does (the scope, never the marker)
    /// and a write: does the probe fail, is the COMMIT discarded, does the session survive?</summary>
    [Fact]
    public async Task DX05b_replacement_by_rollback_and_begin()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            await InsertAsync(connection, "dx05b-first");
            await Dx.ExecAsync(connection, "ROLLBACK");
            var bindWhileEnded = Record.Exception(() =>
            {
                using var bound = new NpgsqlBatch(connection, transaction);
            });
            await Dx.ExecAsync(connection, "BEGIN");
            await ScopeAsync(connection, marker: null);
            var markerInReplacement = await Dx.TextAsync(connection, Dx.MarkerStateSql);
            await InsertAsync(connection, "dx05b-second");
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"bind-batch-between-rollback-and-begin={Dx.Exact(bindWhileEnded)} marker-in-replacement={markerInReplacement} probe-and-commit={Dx.Describe(error)}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-first={await Rows("dx05b-first")} rows-second={await Rows("dx05b-second")}");
        Dx.Report("DX-05b", harness, parts);
    }

    /// <summary>A premature COMMIT then BEGIN, then more work: the first part is durable; is the later part's commit
    /// discarded?</summary>
    [Fact]
    public async Task DX05c_premature_commit_and_begin()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            await InsertAsync(connection, "dx05c-first");
            await Dx.ExecAsync(connection, "COMMIT");
            await Dx.ExecAsync(connection, "BEGIN");
            await ScopeAsync(connection, marker: null);
            var markerInReplacement = await Dx.TextAsync(connection, Dx.MarkerStateSql);
            await InsertAsync(connection, "dx05c-second");
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"marker-in-replacement={markerInReplacement} probe-and-commit={Dx.Describe(error)}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-first={await Rows("dx05c-first")} rows-second={await Rows("dx05c-second")}");
        Dx.Report("DX-05c", harness, parts);
    }

    /// <summary>A raw COMMIT alone, and a raw ROLLBACK alone: what do the checks without I/O and the provider's rollback
    /// report, and what would the probe do in autocommit?</summary>
    [Fact]
    public async Task DX05d_transaction_ended_and_not_restarted()
    {
        var harness = "ok";
        var parts = new List<string>();
        foreach (var end in new[] { "COMMIT", "ROLLBACK" })
        {
            var connection = Runtime();
            try
            {
                var marker = Dx.NewMarker();
                await connection.OpenAsync(Dx.Ct);
                var transaction = await BeginAsync(connection, marker);
                await InsertAsync(connection, end == "COMMIT" ? "dx05d-commit" : "dx05d-rollback");
                await Dx.ExecAsync(connection, end);
                var state = connection.FullState;
                var bind = Record.Exception(() =>
                {
                    using var bound = Dx.CommitBatch(connection, transaction, marker);
                });
                var assign = Record.Exception(() =>
                {
                    using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
                });
                var rollback = await Record.ExceptionAsync(() => transaction.RollbackAsync(CancellationToken.None));
                using var unbound = Dx.CommitBatch(connection, transaction: null, marker);
                var unboundError = await Record.ExceptionAsync(() => unbound.ExecuteNonQueryAsync(CancellationToken.None));
                parts.Add($"[{end}-alone state={state} bind-commit-batch={Dx.Exact(bind)} assign-to-command={Dx.Exact(assign)} rollback={Dx.Exact(rollback)} " +
                    $"state-after-rollback-attempt={connection.FullState} probe-without-a-transaction={Dx.Describe(unboundError)}]");
            }
            catch (Exception e)
            {
                harness = Harness(e);
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }

        parts.Add($"rows-after-raw-commit={await Rows("dx05d-commit")} rows-after-raw-rollback={await Rows("dx05d-rollback")}");
        Dx.Report("DX-05d", harness, parts);
    }

    /// <summary>The marker survives a rollback to a savepoint (so it cannot detect one), and RESET ALL removes it.</summary>
    [Fact]
    public async Task DX05e_savepoint_and_reset_all()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            await InsertAsync(connection, "dx05e-kept");
            await Dx.ExecAsync(connection, "SAVEPOINT dx");
            await InsertAsync(connection, "dx05e-undone");
            await Dx.ExecAsync(connection, "ROLLBACK TO SAVEPOINT dx");
            var afterSavepoint = await Dx.TextAsync(connection, Dx.MarkerStateSql);
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var commit = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"marker-after-rollback-to-savepoint={afterSavepoint} commit-with-probe={Dx.Describe(commit)}");

            var second = Dx.NewMarker();
            var transaction2 = await BeginAsync(connection, second);
            await InsertAsync(connection, "dx05e-reset");
            var reset = await Record.ExceptionAsync(() => Dx.ExecAsync(connection, "RESET ALL"));
            var markerAfterReset = await Dx.TryTextAsync(connection, Dx.MarkerStateSql);
            var scopeAfterReset = await Dx.TryTextAsync(connection, "SELECT coalesce(current_setting('app.workspace_id', true), '') = ''");
            using var batch2 = Dx.CommitBatch(connection, transaction2, second);
            var commit2 = await Record.ExceptionAsync(() => batch2.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"reset-all={Dx.Describe(reset)} marker-after-reset-all={markerAfterReset} scope-empty-after-reset-all={scopeAfterReset} probe-and-commit={Dx.Describe(commit2)}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction2));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-kept={await Rows("dx05e-kept")} rows-undone={await Rows("dx05e-undone")} rows-reset={await Rows("dx05e-reset")}");
        Dx.Report("DX-05e", harness, parts);
    }

    /// <summary>In an aborted transaction the probe fails with the aborted state first (the existing refusal), never with
    /// the marker's signal.</summary>
    [Fact]
    public async Task DX05f_aborted_transaction()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            await InsertAsync(connection, "dx05f");
            var swallowed = await Record.ExceptionAsync(() => Dx.ExecAsync(connection, "SELECT 1 / 0"));
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"swallowed={Dx.Describe(swallowed)} probe-and-commit={Dx.Describe(error)}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx05f")}");
        Dx.Report("DX-05f", harness, parts);
    }

    // ---- DX-06: server-side session timeouts from the connection's startup options ----------------------------------

    /// <summary>Do startup options become session defaults that survive the pool reset (also after a session-level SET)?
    /// Which value wins when an option is given twice? Does the real runtime data source accept them?</summary>
    [Fact]
    public async Task DX06a_startup_options_precedence_and_pool_reset()
    {
        var harness = "ok";
        var parts = new List<string>();
        var csb = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 1,
            Options = "-c statement_timeout=7000 -c statement_timeout=1500 -c idle_in_transaction_session_timeout=9000 -c transaction_timeout=11000",
        };
        try
        {
            await using (var source = NpgsqlDataSource.Create(csb.ConnectionString))
            {
                string pid1;
                await using (var c1 = await source.OpenConnectionAsync(Dx.Ct))
                {
                    pid1 = await Dx.TextAsync(c1, "SELECT pg_backend_pid()");
                    parts.Add($"given-twice-7000-then-1500={await Dx.TextAsync(c1, "SHOW statement_timeout")} idle-in-transaction={await Dx.TextAsync(c1, "SHOW idle_in_transaction_session_timeout")} " +
                        $"transaction-timeout={await Dx.TextAsync(c1, "SHOW transaction_timeout")}");
                    await Dx.ExecAsync(c1, "SET statement_timeout = 0");
                    parts.Add($"after-session-set-0={await Dx.TextAsync(c1, "SHOW statement_timeout")}");
                }

                await using (var c2 = await source.OpenConnectionAsync(Dx.Ct))
                {
                    var pid2 = await Dx.TextAsync(c2, "SELECT pg_backend_pid()");
                    parts.Add($"same-backend-after-pool-return={pid1 == pid2} statement-timeout-after-pool-return={await Dx.TextAsync(c2, "SHOW statement_timeout")} " +
                        $"idle-in-transaction-after-pool-return={await Dx.TextAsync(c2, "SHOW idle_in_transaction_session_timeout")}");
                }
            }

            try
            {
                await using var real = RuntimeDataSource.Create(csb.ConnectionString);
                await using var c3 = await real.DataSource.OpenConnectionAsync(Dx.Ct);
                parts.Add($"real-runtime-data-source=opened statement-timeout={await Dx.TextAsync(c3, "SHOW statement_timeout")}");
            }
            catch (Exception e)
            {
                parts.Add($"real-runtime-data-source=REFUSED({Dx.Describe(e)})");
            }
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }

        Dx.Report("DX-06a", harness, parts);
    }

    /// <summary>statement_timeout from the startup options ends a COMMIT held before its commit record: which error, and
    /// is the session intact?</summary>
    [Fact]
    public async Task DX06b_statement_timeout_ends_a_held_commit()
    {
        var harness = "ok";
        var parts = new List<string>();
        NpgsqlConnection? admin = null;
        Task<int>? running = null;
        var connection = Runtime(static csb => csb.Options = "-c statement_timeout=1500");
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx-commit-wait-06b");
            admin = await LockAsync();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var watch = Stopwatch.StartNew();
            var started = batch.ExecuteNonQueryAsync(CancellationToken.None);
            running = started;
            var error = await Record.ExceptionAsync(() => started.WaitAsync(TimeSpan.FromSeconds(15), Dx.Ct));
            watch.Stop();
            parts.Add($"error={Dx.Describe(error)} elapsed-ms={watch.ElapsedMilliseconds / 100 * 100} lock-still-held=True");
            parts.Add(started.IsCompleted ? await Dx.AfterFailureAsync(connection, transaction) : "batch-still-running");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await ReleaseAsync(admin);
            parts.Add($"after-lock-release={await SettleAsync(running)}");
            await connection.DisposeAsync();
        }

        await Task.Delay(300, Dx.Ct);
        parts.Add($"rows-after-release={await Rows("dx-commit-wait-06b")}");
        Dx.Report("DX-06b", harness, parts);
    }

    /// <summary>idle_in_transaction_session_timeout ends a parked transaction: what does the next command see?</summary>
    [Fact]
    public async Task DX06c_idle_in_transaction_timeout_ends_a_parked_transaction()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime(static csb => csb.Options = "-c idle_in_transaction_session_timeout=1000");
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx06c");
            await Task.Delay(2500, Dx.Ct);
            var stateBefore = connection.FullState;
            var next = await Record.ExceptionAsync(() => Dx.ExecAsync(connection, "SELECT 1"));
            parts.Add($"state-before-next-command={stateBefore} next-command={Dx.Describe(next)}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx06c")}");
        Dx.Report("DX-06c", harness, parts);
    }

    /// <summary>transaction_timeout fires while the commit batch is held before its commit record: which error, and is
    /// the session reported as lost?</summary>
    [Fact]
    public async Task DX06d_transaction_timeout_during_a_held_commit()
    {
        var harness = "ok";
        var parts = new List<string>();
        NpgsqlConnection? admin = null;
        Task<int>? running = null;
        var connection = Runtime(static csb => csb.Options = "-c transaction_timeout=1500");
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx-commit-wait-06d");
            admin = await LockAsync();
            using var batch = Dx.CommitBatch(connection, transaction, marker: null);
            var watch = Stopwatch.StartNew();
            var started = batch.ExecuteNonQueryAsync(CancellationToken.None);
            running = started;
            var error = await Record.ExceptionAsync(() => started.WaitAsync(TimeSpan.FromSeconds(15), Dx.Ct));
            watch.Stop();
            parts.Add($"error={Dx.Describe(error)} elapsed-ms={watch.ElapsedMilliseconds / 100 * 100} lock-still-held=True");
            parts.Add(started.IsCompleted ? await Dx.AfterFailureAsync(connection, transaction) : "batch-still-running");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await ReleaseAsync(admin);
            parts.Add($"after-lock-release={await SettleAsync(running)}");
            await connection.DisposeAsync();
        }

        await Task.Delay(300, Dx.Ct);
        parts.Add($"rows-after-release={await Rows("dx-commit-wait-06d")}");
        Dx.Report("DX-06d", harness, parts);
    }

    /// <summary>transaction_timeout fires while a statement of the work is running (before any commit): which error?</summary>
    [Fact]
    public async Task DX06e_transaction_timeout_during_the_work()
    {
        var harness = "ok";
        var parts = new List<string>();
        var connection = Runtime(static csb => csb.Options = "-c transaction_timeout=1000");
        try
        {
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker: null);
            await InsertAsync(connection, "dx06e");
            var watch = Stopwatch.StartNew();
            var statement = await Record.ExceptionAsync(() => Dx.ExecAsync(connection, "SELECT pg_sleep(4)"));
            watch.Stop();
            parts.Add($"running-statement={Dx.Describe(statement)} elapsed-ms={watch.ElapsedMilliseconds / 100 * 100}");
            parts.Add(await Dx.AfterFailureAsync(connection, transaction));
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        parts.Add($"rows-after={await Rows("dx06e")}");
        Dx.Report("DX-06e", harness, parts);
    }

    // ---- DX-07: tenant idempotency after a lost acknowledgement --------------------------------------------------------

    /// <summary>The idempotent command's transaction (reservation, effect, outbox row, receipt) commits, but the
    /// acknowledgement is lost. Does the same key replay, with exactly one effect? What does another payload get?</summary>
    [Fact]
    public async Task DX07_idempotent_replay_after_a_lost_acknowledgement()
    {
        const string Name = "dx-commit-wait-07";
        const string Key = "k-dx07-ack-lost-0001";
        var harness = "ok";
        var parts = new List<string>();
        var target = new NpgsqlConnectionStringBuilder(_db.RuntimeConnectionString);
        await using var relay = new DxRelay(target.Host!, target.Port);
        await using var first = MessagingHarness.Create(_db, runtime: csb =>
        {
            csb.MaxPoolSize = 1;
            csb.Host = "127.0.0.1";
            csb.Port = relay.Port;
        });
        await using var second = MessagingHarness.Create(_db);
        NpgsqlConnection? admin = null;
        try
        {
            admin = await LockAsync();
            var running = Task.Run(() => first.CreateParentAsync(_wa, Name, Key), CancellationToken.None);
            var pid = await Dx.WaitInCommitAsync(admin, () => running.IsCompleted);
            relay.WithholdServerToClient(); // the client never receives the COMMIT's answer
            await ReleaseAsync(admin); // the server finishes the COMMIT
            admin = null;
            var applied = await WaitRowsAsync(Name, TimeSpan.FromSeconds(10));
            relay.ResetWithheldClients(); // the transport fails without any server error
            Result<Guid>? firstResult = null;
            var firstError = await Record.ExceptionAsync(async () => firstResult = await running.WaitAsync(TimeSpan.FromSeconds(20), Dx.Ct));
            parts.Add($"waited-in-commit={pid is not null} applied-on-server-before-reset={applied} first-attempt-error={Dx.Describe(firstError)} " +
                $"first-attempt-returned={(firstResult is null ? "nothing" : "a-result")}");

            var committedId = await Dx.AdminTextAsync(_db.AdminConnectionString, "SELECT id::text FROM tenancy_probe.parents WHERE name = $1", Name);
            var receipts = await Dx.AdminTextAsync(
                _db.AdminConnectionString, "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1 AND status_code IS NOT NULL", _wa);
            parts.Add($"completed-idempotency-rows-after-first-attempt={receipts}");

            Result<Guid>? replay = null;
            var replayError = await Record.ExceptionAsync(async () => replay = await second.CreateParentAsync(_wa, Name, Key).WaitAsync(TimeSpan.FromSeconds(20), Dx.Ct));
            var replayKind = replay switch
            {
                null => "nothing",
                { IsSuccess: true } ok => ok.Value.ToString() == committedId ? "the-committed-resource" : "ANOTHER-resource",
                { } failed => $"error:{failed.Error.Code}",
            };
            parts.Add($"same-key-same-payload={replayKind} same-key-error={Dx.Describe(replayError)}");

            Result<Guid>? conflict = null;
            var conflictError = await Record.ExceptionAsync(async () =>
                conflict = await second.CreateParentAsync(_wa, "dx07-other-payload", Key).WaitAsync(TimeSpan.FromSeconds(20), Dx.Ct));
            var conflictKind = conflict switch
            {
                null => "nothing",
                { IsSuccess: true } => "SUCCESS",
                { } failed => $"error:{failed.Error.Code}",
            };
            parts.Add($"same-key-other-payload={conflictKind} other-payload-error={Dx.Describe(conflictError)}");
        }
        catch (Exception e)
        {
            harness = Harness(e);
        }
        finally
        {
            await ReleaseAsync(admin);
        }

        var outbox = await Dx.AdminTextAsync(_db.AdminConnectionString, "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1", _wa);
        var keys = await Dx.AdminTextAsync(_db.AdminConnectionString, "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1", _wa);
        parts.Add($"effect-rows={await Rows(Name)} other-payload-rows={await Rows("dx07-other-payload")} outbox-rows={outbox} idempotency-rows={keys}");
        Dx.Report("DX-07", harness, parts);
    }
}

/// <summary>DX-03 and DX-05 with the control-plane role (<c>docrelay_control</c>): the same statement shapes, with the
/// marker folded into the user-scope statement.</summary>
public sealed class P1D2ControlRoleDiagnosticTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string UserScopeAndMarkerSql = "SELECT set_config('app.user_id', $1, true), set_config('app.docrelay_tx_owner', $2, true)";

    private IsolatedDatabase _db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    public async ValueTask InitializeAsync()
    {
        _db = await IsolatedDatabase.CreateAsync(fixture, nameof(P1D2ControlRoleDiagnosticTests));
        _h = IdentityHarness.Create(_db);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(_db, "SELECT id FROM identity.users");
        await Admin.ExecAsync(_db, """
            CREATE FUNCTION identity.dx_commit_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.concurrency_stamp LIKE 'dx-commit-fail%' THEN
                RAISE EXCEPTION 'synthetic commit failure';
              END IF;
              RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER dx_commit_hook AFTER UPDATE ON identity.users
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION identity.dx_commit_hook();
            """);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, _db);

    private NpgsqlConnection Control() =>
        new(new NpgsqlConnectionStringBuilder(_db.ControlConnectionString) { Pooling = false }.ConnectionString);

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(_db, "SELECT concurrency_stamp FROM identity.users");

    private async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection, string marker)
    {
        var transaction = await connection.BeginTransactionAsync(Dx.Ct);
        await Dx.ExecAsync(connection, UserScopeAndMarkerSql, _account.ToString("D"), marker);
        return transaction;
    }

    private Task<int> WriteStampAsync(NpgsqlConnection connection, string stamp) =>
        Dx.ExecAsync(connection, "UPDATE identity.users SET concurrency_stamp = $1 WHERE id = $2", stamp, _account);

    [Fact]
    public async Task DX03k_DX05k_control_role_marker_and_commit_failures()
    {
        var harness = "ok";
        var parts = new List<string>();
        var before = await StampAsync();

        // (1) A healthy marked commit.
        var connection = Control();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            var written = await WriteStampAsync(connection, "dx-ok");
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"[healthy rows-written={written} commit-with-probe={Dx.Describe(error)} state={connection.FullState}]");
        }
        catch (Exception e)
        {
            harness = $"HARNESS-ERROR(healthy):{Dx.Describe(e)}";
        }
        finally
        {
            await connection.DisposeAsync();
        }

        var afterHealthy = await StampAsync();

        // (2) The server rejects the COMMIT.
        connection = Control();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            await WriteStampAsync(connection, "dx-commit-fail-1");
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"[rejected commit={Dx.Describe(error)} {await Dx.AfterFailureAsync(connection, transaction)}]");
        }
        catch (Exception e)
        {
            harness = $"HARNESS-ERROR(rejected):{Dx.Describe(e)}";
        }
        finally
        {
            await connection.DisposeAsync();
        }

        var afterRejected = await StampAsync();

        // (3) ROLLBACK then BEGIN behind the transaction, then a write.
        connection = Control();
        try
        {
            var marker = Dx.NewMarker();
            await connection.OpenAsync(Dx.Ct);
            var transaction = await BeginAsync(connection, marker);
            await WriteStampAsync(connection, "dx-lost");
            await Dx.ExecAsync(connection, "ROLLBACK");
            await Dx.ExecAsync(connection, "BEGIN");
            var markerInReplacement = await Dx.TextAsync(connection, Dx.MarkerStateSql);
            await WriteStampAsync(connection, "dx-replacement");
            using var batch = Dx.CommitBatch(connection, transaction, marker);
            var error = await Record.ExceptionAsync(() => batch.ExecuteNonQueryAsync(CancellationToken.None));
            parts.Add($"[replaced marker-in-replacement={markerInReplacement} probe-and-commit={Dx.Describe(error)} {await Dx.AfterFailureAsync(connection, transaction)}]");
        }
        catch (Exception e)
        {
            harness = $"HARNESS-ERROR(replaced):{Dx.Describe(e)}";
        }
        finally
        {
            await connection.DisposeAsync();
        }

        var afterReplaced = await StampAsync();
        parts.Add($"stamp-changed-by-healthy={afterHealthy == "dx-ok" && before != afterHealthy} stamp-unchanged-by-rejected={afterRejected == afterHealthy} " +
            $"stamp-unchanged-by-replaced={afterReplaced == afterRejected}");
        Dx.Report("DX-03k/05k", harness, parts);
    }
}
