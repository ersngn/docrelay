using Npgsql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>Holds a COMMIT inside a test-only deferred trigger that waits on an advisory lock (never a sleep).</summary>
internal static class CommitHold
{
    /// <summary>
    /// Takes the advisory lock, starts <paramref name="operation"/>, waits until a backend of <paramref name="role"/>
    /// waits on that lock inside COMMIT, runs <paramref name="whileHeld"/> with the running operation, then releases the
    /// lock. Returns the running operation.
    /// </summary>
    public static async Task<Task<T>> RunAsync<T>(
        string adminConnectionString, long lockKey, string role, Func<Task<T>> operation, Func<Task<T>, NpgsqlConnection, Task> whileHeld,
        CancellationToken cancellationToken)
    {
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync(cancellationToken);
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock($1)", admin))
        {
            take.Parameters.Add(new NpgsqlParameter { Value = lockKey });
            await take.ExecuteNonQueryAsync(cancellationToken);
        }

        var running = Task.Run(operation, CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using var waiting = new NpgsqlCommand("""
                SELECT count(*) > 0 FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid
                WHERE l.locktype = 'advisory' AND NOT l.granted AND a.datname = current_database()
                  AND a.usename = $1 AND a.query ILIKE '%COMMIT%'
                """, admin);
            waiting.Parameters.Add(new NpgsqlParameter { Value = role });
            if ((bool)(await waiting.ExecuteScalarAsync(cancellationToken))!)
            {
                break;
            }

            Assert.True(DateTime.UtcNow < deadline, "no backend ever waited inside COMMIT");
            Assert.False(running.IsCompleted, "the operation ended before reaching COMMIT");
            await Task.Delay(20, cancellationToken);
        }

        await whileHeld(running, admin);
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", admin))
        {
            release.Parameters.Add(new NpgsqlParameter { Value = lockKey });
            await release.ExecuteNonQueryAsync(cancellationToken);
        }

        return running;
    }

    /// <summary>Waits until the operation ended by itself while its COMMIT is still held.</summary>
    public static async Task UntilEndedAsync<T>(Task<T> running, TimeSpan timeout, CancellationToken cancellationToken) =>
        await Record.ExceptionAsync(() => running.WaitAsync(timeout, cancellationToken));
}
