using System.Globalization;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The time limits and the pool size one restricted data source is built with (P1-D.2, ADR-015 A4.6). They are forced
/// by <see cref="RoleVerifyingDataSource"/> whatever the connection string says.
/// <list type="bullet">
/// <item><b>Server side</b> (session defaults sent as startup options, so they survive the pool reset): the statement,
/// idle-in-transaction and transaction limits. The statement limit never acts on the commit step.</item>
/// <item><b>Client side:</b> the command timeout, the commit bound (the commit batch's own timeout), the provider's
/// cancellation wait, and the connect and pool-wait timeout.</item>
/// </list>
/// <see cref="Pinned"/> holds the approved initial development and test defaults; production values are an open
/// deployment decision. No host supplies a time limit: the only input of a host is its pool size. A value that would
/// switch a bound off (zero, negative, or a duration the provider would round to zero) is rejected, so a short test
/// value can never silently remove a bound.
/// </summary>
internal sealed record DataSourceLimits
{
    internal DataSourceLimits(
        TimeSpan statementTimeout, TimeSpan idleInTransactionTimeout, TimeSpan transactionTimeout,
        TimeSpan commandTimeout, TimeSpan commitTimeout, TimeSpan cancellationTimeout, TimeSpan connectTimeout, int maxPoolSize)
    {
        StatementTimeout = Whole(statementTimeout, TimeSpan.FromMilliseconds(1), nameof(statementTimeout));
        IdleInTransactionTimeout = Whole(idleInTransactionTimeout, TimeSpan.FromMilliseconds(1), nameof(idleInTransactionTimeout));
        TransactionTimeout = Whole(transactionTimeout, TimeSpan.FromMilliseconds(1), nameof(transactionTimeout));
        CommandTimeout = Whole(commandTimeout, TimeSpan.FromSeconds(1), nameof(commandTimeout));
        CommitTimeout = Whole(commitTimeout, TimeSpan.FromSeconds(1), nameof(commitTimeout));
        CancellationTimeout = Whole(cancellationTimeout, TimeSpan.FromMilliseconds(1), nameof(cancellationTimeout));
        ConnectTimeout = Whole(connectTimeout, TimeSpan.FromSeconds(1), nameof(connectTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPoolSize, 1);
        MaxPoolSize = maxPoolSize;
    }

    /// <summary><c>statement_timeout</c>: the server ends a statement of the work that runs longer.</summary>
    internal TimeSpan StatementTimeout { get; }

    /// <summary><c>idle_in_transaction_session_timeout</c>: the server ends a session parked inside a transaction.</summary>
    internal TimeSpan IdleInTransactionTimeout { get; }

    /// <summary><c>transaction_timeout</c>: the server ends a session whose transaction runs longer.</summary>
    internal TimeSpan TransactionTimeout { get; }

    /// <summary>The provider's command timeout for statements of the work.</summary>
    internal TimeSpan CommandTimeout { get; }

    /// <summary>The commit bound: the timeout of the commit batch.</summary>
    internal TimeSpan CommitTimeout { get; }

    /// <summary>How long the provider waits for the answer to its cancel request before it breaks the connection.</summary>
    internal TimeSpan CancellationTimeout { get; }

    /// <summary>The provider's connect timeout, which is also the wait for a pool slot and for its cancel connection.</summary>
    internal TimeSpan ConnectTimeout { get; }

    internal int MaxPoolSize { get; }

    /// <summary>
    /// The calculated upper end of the provider's wait for a commit that is never answered: the commit bound, the
    /// provider's cancel connection with its one retry, and the cancellation wait, added up (the conservative sum, also
    /// when a first cancel attempt times out and the retry gets through). A provider-level figure under stated
    /// conditions, not a wall-clock guarantee.
    /// </summary>
    internal TimeSpan WorstCaseCommitWait => CommitTimeout + ConnectTimeout + ConnectTimeout + CancellationTimeout;

    /// <summary>The session defaults in the <c>-c name=value</c> form, in milliseconds.</summary>
    internal string StartupOptions => string.Create(CultureInfo.InvariantCulture,
        $"-c statement_timeout={Milliseconds(StatementTimeout)} -c idle_in_transaction_session_timeout={Milliseconds(IdleInTransactionTimeout)} -c transaction_timeout={Milliseconds(TransactionTimeout)}");

    /// <summary>The approved initial development and test defaults, with the pool size the host states.</summary>
    internal static DataSourceLimits Pinned(int maxPoolSize) => new(
        statementTimeout: TimeSpan.FromSeconds(15),
        idleInTransactionTimeout: TimeSpan.FromSeconds(30),
        transactionTimeout: TimeSpan.FromSeconds(60),
        commandTimeout: TimeSpan.FromSeconds(20),
        commitTimeout: TimeSpan.FromSeconds(20),
        cancellationTimeout: TimeSpan.FromSeconds(2),
        connectTimeout: TimeSpan.FromSeconds(5),
        maxPoolSize);

    internal static int Seconds(TimeSpan value) => checked((int)(value.Ticks / TimeSpan.TicksPerSecond));

    internal static int Milliseconds(TimeSpan value) => checked((int)(value.Ticks / TimeSpan.TicksPerMillisecond));

    // At least one whole unit and nothing lost to rounding: zero would mean "no limit" to the provider and the server.
    private static TimeSpan Whole(TimeSpan value, TimeSpan unit, string name)
    {
        if (value < unit || value.Ticks % unit.Ticks != 0 || value.Ticks / unit.Ticks > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(name, value, $"A limit must be a whole, positive multiple of {unit}; zero would switch the bound off.");
        }

        return value;
    }
}

/// <summary>
/// What a host states about its database resources (P1-D.2): the pool sizes of its runtime and control-plane data
/// sources, as code constants, and the host shutdown timeout. A host registers its value as a singleton; a composition
/// that registers none gets the API sizes. The scheduler data source exists only in the Worker and has one size.
/// These are initial development and test defaults; production values depend on the deployment's connection budget.
/// </summary>
public sealed record HostDatabaseLimits
{
    internal const int SchedulerPoolSize = 4;

    /// <summary>The mailer data source exists only in the Worker; the relay holds at most one connection at a time (I01-T04).</summary>
    internal const int MailerPoolSize = 2;

    internal HostDatabaseLimits(int runtimePoolSize, int controlPoolSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(runtimePoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(controlPoolSize, 1);
        RuntimePoolSize = runtimePoolSize;
        ControlPoolSize = controlPoolSize;
    }

    public static HostDatabaseLimits Api { get; } = new(runtimePoolSize: 20, controlPoolSize: 10);

    public static HostDatabaseLimits Worker { get; } = new(runtimePoolSize: 4, controlPoolSize: 2);

    /// <summary>
    /// The host shutdown timeout, above the calculated worst-case wait of a commit in flight (32 s with the pinned
    /// limits), so a graceful shutdown lets that commit end or be classified.
    /// </summary>
    public static TimeSpan ShutdownTimeout { get; } = TimeSpan.FromSeconds(35);

    public int RuntimePoolSize { get; }

    public int ControlPoolSize { get; }
}
