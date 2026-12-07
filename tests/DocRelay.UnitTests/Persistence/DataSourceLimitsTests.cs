using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.UnitTests.Persistence;

/// <summary>
/// P1-D.2 (TC-01, unit part; TC-09's value): the time limits and pool sizes the three restricted data sources force,
/// checked without a database. A connection string cannot weaken a pinned value, the pinned values are the approved
/// ones and keep their ordering, and a value that would switch a bound off is rejected.
/// </summary>
public sealed class DataSourceLimitsTests
{
    // Every pinned setting, overridden the weakest way a connection string can.
    private const string Overriding =
        "Host=design-time.invalid;Database=unit;Pooling=false;Command Timeout=0;Cancellation Timeout=0;Timeout=0;Minimum Pool Size=7;" +
        "Maximum Pool Size=77;Options=-c statement_timeout=0 -c idle_in_transaction_session_timeout=0 -c transaction_timeout=0";

    private const string PinnedOptions =
        "-c statement_timeout=15000 -c idle_in_transaction_session_timeout=30000 -c transaction_timeout=60000";

    private static DataSourceLimits Limits(
        double statement = 15, double idle = 30, double transaction = 60, double command = 20, double commit = 20,
        double cancellation = 2, double connect = 5, int pool = 1) => new(
        TimeSpan.FromSeconds(statement), TimeSpan.FromSeconds(idle), TimeSpan.FromSeconds(transaction), TimeSpan.FromSeconds(command),
        TimeSpan.FromSeconds(commit), TimeSpan.FromSeconds(cancellation), TimeSpan.FromSeconds(connect), pool);

    internal static void AssertEffective(string name, NpgsqlDataSource source, DataSourceLimits expected, string? optionsBefore = null)
    {
        var settings = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        Assert.True(DataSourceLimits.Seconds(expected.CommandTimeout) == settings.CommandTimeout, $"{name}: CommandTimeout {settings.CommandTimeout}");
        Assert.True(DataSourceLimits.Milliseconds(expected.CancellationTimeout) == settings.CancellationTimeout, $"{name}: CancellationTimeout {settings.CancellationTimeout}");
        Assert.True(DataSourceLimits.Seconds(expected.ConnectTimeout) == settings.Timeout, $"{name}: Timeout {settings.Timeout}");
        Assert.True(settings.Pooling, $"{name}: Pooling"); // without a pool the pool size and the pool wait bound nothing
        Assert.True(settings.MinPoolSize == 0, $"{name}: MinPoolSize {settings.MinPoolSize}");
        Assert.True(expected.MaxPoolSize == settings.MaxPoolSize, $"{name}: MaxPoolSize {settings.MaxPoolSize}");
        // The forced session defaults come last, after anything the connection string carried: the later value wins.
        var options = optionsBefore is null ? expected.StartupOptions : $"{optionsBefore} {expected.StartupOptions}";
        Assert.True(options == settings.Options, $"{name}: Options '{settings.Options}'");
    }

    /// <summary>TC-01: a connection string that overrides every pinned value changes none of them, on all three sources.</summary>
    [Fact]
    public void A_connection_string_cannot_weaken_a_pinned_limit_on_any_role_verified_data_source()
    {
        const string carried = "-c statement_timeout=0 -c idle_in_transaction_session_timeout=0 -c transaction_timeout=0";
        using var runtime = RuntimeDataSource.Create(Overriding);
        using var control = ControlPlaneDataSource.Create(Overriding);
        using var scheduler = SchedulerDataSource.Create(Overriding);

        AssertEffective("runtime", runtime.DataSource, DataSourceLimits.Pinned(20), carried);
        AssertEffective("control", control.DataSource, DataSourceLimits.Pinned(10), carried);
        AssertEffective("scheduler", scheduler.DataSource, DataSourceLimits.Pinned(4), carried);
        Assert.Equal(DataSourceLimits.Pinned(20), runtime.Limits);
        Assert.Equal(DataSourceLimits.Pinned(10), control.Limits);
        Assert.Equal(DataSourceLimits.Pinned(4), scheduler.Limits);
    }

    /// <summary>TC-01: without options in the connection string the forced options stand alone, so the provider never
    /// falls back to the environment's default options.</summary>
    [Fact]
    public void The_startup_options_are_always_set()
    {
        using var runtime = RuntimeDataSource.Create("Host=design-time.invalid;Database=unit");

        Assert.Equal(PinnedOptions, new NpgsqlConnectionStringBuilder(runtime.DataSource.ConnectionString).Options);
    }

    /// <summary>The approved initial development and test defaults (P1-D.2 evidence §8.2), and what the executors and the
    /// builder derive from them.</summary>
    [Fact]
    public void The_pinned_limits_are_the_approved_values()
    {
        var pinned = DataSourceLimits.Pinned(20);

        Assert.Equal(TimeSpan.FromSeconds(15), pinned.StatementTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), pinned.IdleInTransactionTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), pinned.TransactionTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), pinned.CommandTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), pinned.CommitTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), pinned.CancellationTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), pinned.ConnectTimeout);
        Assert.Equal(PinnedOptions, pinned.StartupOptions);
        Assert.Equal(TimeSpan.FromSeconds(35), HostDatabaseLimits.ShutdownTimeout);
        Assert.Equal((20, 10), (HostDatabaseLimits.Api.RuntimePoolSize, HostDatabaseLimits.Api.ControlPoolSize));
        Assert.Equal((4, 2), (HostDatabaseLimits.Worker.RuntimePoolSize, HostDatabaseLimits.Worker.ControlPoolSize));
        Assert.Equal(4, HostDatabaseLimits.SchedulerPoolSize);
    }

    /// <summary>The ordering the values must keep (P1-D.2 evidence §2.6.4 item 4): the server ends a slow statement
    /// before the client gives up; the commit bound is not below the command timeout; the calculated worst-case commit
    /// wait stays below the host shutdown timeout and below the worker's lease margin; the idle and transaction limits
    /// are above the statement limit, and the transaction limit is below the lease.</summary>
    [Fact]
    public void The_pinned_limits_keep_their_ordering()
    {
        var pinned = DataSourceLimits.Pinned(20);
        var lease = new JobRuntimeOptions().Lease;

        Assert.True(pinned.StatementTimeout < pinned.CommandTimeout);
        Assert.True(pinned.CommitTimeout >= pinned.CommandTimeout);
        Assert.Equal(TimeSpan.FromSeconds(32), pinned.WorstCaseCommitWait); // Cc + 2W + K: commit bound, cancel connection and its retry, cancellation wait
        Assert.True(pinned.WorstCaseCommitWait < HostDatabaseLimits.ShutdownTimeout);
        Assert.True(pinned.WorstCaseCommitWait < lease / 3);
        Assert.True(pinned.IdleInTransactionTimeout > pinned.StatementTimeout);
        Assert.True(pinned.TransactionTimeout > pinned.IdleInTransactionTimeout);
        Assert.True(pinned.TransactionTimeout < lease);
    }

    /// <summary>The worst case adds up every wait of the provider: the commit bound, both cancel-connection attempts and
    /// the cancellation wait.</summary>
    [Fact]
    public void The_worst_case_commit_wait_adds_up_every_provider_wait()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), Limits(commit: 2, connect: 1, cancellation: 1).WorstCaseCommitWait);
        Assert.Equal(TimeSpan.FromSeconds(11), Limits(commit: 2, connect: 3, cancellation: 3).WorstCaseCommitWait);
    }

    public static TheoryData<string, Func<object>> Disabling() => new()
    {
        { "statement 0", () => Limits(statement: 0) },
        { "statement negative", () => Limits(statement: -1) },
        { "statement below a millisecond", () => new DataSourceLimits(TimeSpan.FromTicks(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), 1) },
        { "idle 0", () => Limits(idle: 0) },
        { "transaction 0", () => Limits(transaction: 0) },
        { "command 0", () => Limits(command: 0) },
        { "command below a second", () => Limits(command: 0.5) },
        { "command not whole seconds", () => Limits(command: 1.5) },
        { "commit 0", () => Limits(commit: 0) },
        { "commit below a second", () => Limits(commit: 0.999) },
        { "cancellation 0", () => Limits(cancellation: 0) },
        { "cancellation negative", () => Limits(cancellation: -1) },
        { "connect 0", () => Limits(connect: 0) },
        { "connect below a second", () => Limits(connect: 0.2) },
        { "pool 0", () => Limits(pool: 0) },
    };

    /// <summary>A value that the provider or the server would read as "no limit" is rejected at construction.</summary>
    [Theory]
    [MemberData(nameof(Disabling))]
    public void A_limit_that_would_switch_a_bound_off_is_rejected(string name, Func<object> build)
    {
        _ = name;
        Assert.Throws<ArgumentOutOfRangeException>(() => build());
    }

    /// <summary>Short values tests use are accepted and reach the provider and the server unchanged.</summary>
    [Fact]
    public void Short_whole_values_are_accepted_and_applied()
    {
        var limits = new DataSourceLimits(
            TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), maxPoolSize: 1);
        using var runtime = RuntimeDataSource.Create("Host=design-time.invalid;Database=unit", limits);

        Assert.Equal("-c statement_timeout=1500 -c idle_in_transaction_session_timeout=2000 -c transaction_timeout=3000", limits.StartupOptions);
        AssertEffective("runtime", runtime.DataSource, limits);
        Assert.Equal(1, DataSourceLimits.Seconds(runtime.Limits.CommitTimeout));
    }

    /// <summary>The negative control of the effective-settings assertion: it fails for a source built with other limits.</summary>
    [Fact]
    public void The_effective_settings_assertion_detects_other_limits()
    {
        using var other = RuntimeDataSource.Create("Host=design-time.invalid;Database=unit", Limits(command: 21, pool: 20));

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertEffective("runtime", other.DataSource, DataSourceLimits.Pinned(20)));
    }
}
