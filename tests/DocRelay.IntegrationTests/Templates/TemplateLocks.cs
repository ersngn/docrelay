using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Npgsql;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// Deterministic lock synchronization for T02 (the C01 technique, design §12.2 "external lock-holding sessions or hooks,
/// never sleeps"): an administrator transaction holds a competing lock until the test ends it, and every wait is observed
/// in <c>pg_stat_activity</c> / <c>pg_blocking_pids</c>, never assumed from timing.
/// </summary>
internal static class TemplateLocks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class Gate(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async Task<int> PidAsync() => (int)(await ScalarAsync("SELECT pg_backend_pid()"))!;

        public async Task<int> ExecAsync(string sql, params object[] values)
        {
#pragma warning disable CA2100 // test-only constant statements; values are bind parameters
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            return await command.ExecuteNonQueryAsync(Ct);
        }

        public async Task<object?> ScalarAsync(string sql)
        {
#pragma warning disable CA2100
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            return await command.ExecuteScalarAsync(Ct);
        }

        public Task CommitAsync() => transaction.CommitAsync(Ct);

        public Task RollbackAsync() => transaction.RollbackAsync(Ct);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    public static async Task<Gate> GateAsync(TemplateTestKit kit, string sql, params object[] values)
    {
        ArgumentNullException.ThrowIfNull(kit);
        var connection = await kit.Workspaces.OpenAdminAsync();
        var transaction = await connection.BeginTransactionAsync(Ct);
        var gate = new Gate(connection, transaction);
        await gate.ExecAsync("SET LOCAL deadlock_timeout = '10min'"); // never the deadlock victim
        if (sql.Length > 0)
        {
            await gate.ExecAsync(sql, values);
        }

        return gate;
    }

    /// <summary>The pid of the first API (<c>docrelay_app</c>) session waiting on a lock, once <paramref name="count"/> are.</summary>
    public static async Task<int> BlockedAppPidAsync(IDatabaseEndpoints db, int count = 1)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            var pids = await Admin.ColumnAsync<int>(db, """
                SELECT pid FROM pg_stat_activity
                WHERE datname = current_database() AND usename = 'docrelay_app' AND wait_event_type = 'Lock' ORDER BY backend_start, pid
                """);
            if (pids.Count >= count)
            {
                return pids[0];
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"fewer than {count} API sessions ever waited on a lock");
        return 0;
    }

    public static async Task WaitBlockedByAsync(IDatabaseEndpoints db, int waiterPid, int holderPid)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            if (await Admin.ScalarAsync<bool>(db, "SELECT $2 = ANY(pg_blocking_pids($1))", waiterPid, holderPid))
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"backend {waiterPid} was never blocked by {holderPid}");
    }
}
