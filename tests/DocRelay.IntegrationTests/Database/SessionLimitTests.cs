using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// P1-D.2 (TC-02 and the override half of TC-13): the server-side session limits of the three restricted data sources,
/// read on real PostgreSQL as the real roles. They are session defaults from the startup options: they are there on a
/// new connection, survive the pool's reset, and cannot be weakened through the connection string. The refusal half of
/// TC-13 (a preset role, workspace or user) is P1-C's <c>RoleVerificationTests</c>, which stays as it is.
/// </summary>
public sealed class SessionLimitTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string ReadLimits = """
        SELECT (SELECT setting::int FROM pg_settings WHERE name = 'statement_timeout'),
               (SELECT setting::int FROM pg_settings WHERE name = 'idle_in_transaction_session_timeout'),
               (SELECT setting::int FROM pg_settings WHERE name = 'transaction_timeout'),
               (SELECT setting::int FROM pg_settings WHERE name = 'lock_timeout'),
               pg_backend_pid()
        """;

    private IsolatedDatabase db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => db = await IsolatedDatabase.CreateAsync(fixture, nameof(SessionLimitTests));

    public ValueTask DisposeAsync() => db.DisposeAsync();

    public static TheoryData<string> Roles => ["runtime", "control", "scheduler"];

    private string Credentials(string role) => role switch
    {
        "runtime" => db.RuntimeConnectionString,
        "control" => db.ControlConnectionString,
        _ => db.SchedulerConnectionString,
    };

    /// <summary>The real factory of the role, with a pool of one so a reopened connection is the same backend.</summary>
    private static (NpgsqlDataSource Source, IAsyncDisposable Owner) Create(string role, string connectionString)
    {
        var limits = DataSourceLimits.Pinned(maxPoolSize: 1);
        switch (role)
        {
            case "runtime":
                var runtime = RuntimeDataSource.Create(connectionString, limits);
                return (runtime.DataSource, runtime);
            case "control":
                var control = ControlPlaneDataSource.Create(connectionString, limits);
                return (control.DataSource, control);
            default:
                var scheduler = SchedulerDataSource.Create(connectionString, limits);
                return (scheduler.DataSource, scheduler);
        }
    }

    private static async Task<(int Statement, int Idle, int Transaction, int Lock, int Pid)> ReadAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(ReadLimits, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
    }

    /// <summary>TC-02: the limits are session defaults of every connection, and they are back after the connection was
    /// returned to the pool, even when its last user changed one for the session.</summary>
    [Theory]
    [MemberData(nameof(Roles))]
    public async Task The_session_limits_are_defaults_that_survive_the_pool_reset(string role)
    {
        var (source, owner) = Create(role, Credentials(role));
        await using var _ = owner;
        int pid;
        await using (var first = await source.OpenConnectionAsync(Ct))
        {
            var fresh = await ReadAsync(first);
            Assert.Equal((15000, 30000, 60000), (fresh.Statement, fresh.Idle, fresh.Transaction));
            pid = fresh.Pid;
            await using var change = new NpgsqlCommand("SET statement_timeout = 0; SET transaction_timeout = 0", first);
            await change.ExecuteNonQueryAsync(Ct);
            Assert.Equal(0, (await ReadAsync(first)).Statement);
        }

        await using var reused = await source.OpenConnectionAsync(Ct);
        var again = await ReadAsync(reused);
        Assert.Equal(pid, again.Pid); // the same backend, after the pool's reset
        Assert.Equal((15000, 30000, 60000), (again.Statement, again.Idle, again.Transaction));
    }

    /// <summary>TC-13: options in the connection string that switch a limit off lose to the forced ones, which are
    /// appended, not substituted: an option the connection string carries for another setting is still applied.</summary>
    [Theory]
    [MemberData(nameof(Roles))]
    public async Task Options_in_the_connection_string_cannot_switch_a_limit_off(string role)
    {
        var weakened = new NpgsqlConnectionStringBuilder(Credentials(role))
        {
            Options = "-c statement_timeout=0 -c idle_in_transaction_session_timeout=0 -c transaction_timeout=0 -c lock_timeout=4321",
        };
        var (source, owner) = Create(role, weakened.ConnectionString);
        await using var _ = owner;

        await using var connection = await source.OpenConnectionAsync(Ct);
        var limits = await ReadAsync(connection);
        Assert.Equal((15000, 30000, 60000), (limits.Statement, limits.Idle, limits.Transaction));
        Assert.Equal(4321, limits.Lock); // carried through: the forced options were appended
    }

    /// <summary>TC-13: options that end in a backslash (which escapes the separator before the first forced option) never
    /// leave a limit off: the server refuses the connection, or the limits still hold.</summary>
    [Theory]
    [MemberData(nameof(Roles))]
    public async Task Options_ending_in_a_backslash_never_leave_a_limit_off(string role)
    {
        var escaping = new NpgsqlConnectionStringBuilder(Credentials(role)) { Options = "-c lock_timeout=4321\\" };
        var (source, owner) = Create(role, escaping.ConnectionString);
        await using var _ = owner;

        NpgsqlConnection? opened = null;
        var refused = await Record.ExceptionAsync(async () => opened = await source.OpenConnectionAsync(Ct));
        if (opened is null)
        {
            // Fail closed: the server itself refused the session at startup; no connection exists without the limits.
            var server = ExceptionChain.Find<PostgresException>(refused);
            Assert.True(server is { InvariantSeverity: "FATAL" }, $"not refused by the server: {refused?.GetType().Name}");
            return;
        }

        await using (opened)
        {
            var limits = await ReadAsync(opened);
            Assert.Equal((15000, 30000, 60000), (limits.Statement, limits.Idle, limits.Transaction));
        }
    }
}
