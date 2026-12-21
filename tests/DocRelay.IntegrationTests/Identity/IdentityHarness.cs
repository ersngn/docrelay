using System.Collections.Concurrent;
using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Application.Accounts.Register;
using DocRelay.Identity.Application.Accounts.ResendVerification;
using DocRelay.Identity.Application.Accounts.VerifyEmail;
using DocRelay.Identity.Infrastructure;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Verification;
using DocRelay.Identity.Application.Verification;
using DocRelay.IntegrationTests.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>A settable application clock (token issue, expiry and cooldown use only this clock, never the database's).</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>
/// Controls the verification time authority in tests (CR-I01-02): production reads PostgreSQL's clock_timestamp();
/// tests keep that database clock as the base and add a settable offset, or pin an exact instant for boundary tests.
/// </summary>
internal sealed class VerificationTime
{
    private long _offsetTicks;
    private long? _fixedMs;

    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public long? FixedMs => _fixedMs;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

    public void Pin(DateTimeOffset instant) => _fixedMs = instant.ToUnixTimeMilliseconds();
}

internal sealed class TestVerificationClock(DatabaseVerificationClock database, VerificationTime time) : IVerificationClock
{
    public async Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken) =>
        time.FixedMs is { } pinned
            ? DateTimeOffset.FromUnixTimeMilliseconds(pinned)
            : await database.UtcNowAsync(cancellationToken) + time.Offset;
}

/// <summary>Counts password hashing (registration must never hash; activation hashes once).</summary>
internal sealed class CountingPasswordHasher : IPasswordHasher<DocRelayUser>
{
    private readonly PasswordHasher<DocRelayUser> _inner = new();
    private int _hashes;

    public int Hashes => Volatile.Read(ref _hashes);

    public string HashPassword(DocRelayUser user, string password)
    {
        Interlocked.Increment(ref _hashes);
        return _inner.HashPassword(user, password);
    }

    public PasswordVerificationResult VerifyHashedPassword(DocRelayUser user, string hashedPassword, string providedPassword) =>
        _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
}

/// <summary>Captures every log line (formatted message and exception text) for leak assertions.</summary>
/// <summary>
/// The production Identity module composition (IdentityModule + CQRS pipeline) on an isolated database, connected with
/// the real <c>docrelay_control</c> credentials; synthetic token keys and a temporary Data Protection key ring.
/// </summary>
internal sealed class IdentityHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly bool _ownsKeyDirectory;

    private IdentityHarness(ServiceProvider services, IDatabaseEndpoints db, string keyDirectory, bool ownsKeyDirectory, ManualClock clock, CountingPasswordHasher hasher, EventCapture logs, VerificationTime time)
    {
        Time = time;
        _services = services;
        _ownsKeyDirectory = ownsKeyDirectory;
        Db = db;
        KeyDirectory = keyDirectory;
        Clock = clock;
        Hasher = hasher;
        Logs = logs;
    }

    public IDatabaseEndpoints Db { get; }

    public string KeyDirectory { get; }

    /// <summary>The application clock (TimeProvider). Persisted verification state must not depend on it.</summary>
    public ManualClock Clock { get; }

    /// <summary>The verification time authority (database clock + test offset).</summary>
    public VerificationTime Time { get; }

    public CountingPasswordHasher Hasher { get; }

    public EventCapture Logs { get; }

    public IServiceProvider Services => _services;

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>Visibly synthetic document versions (ADR-015 Amendment A5): test configuration only, never a legal text.</summary>
    public const string TermsVersion = "synthetic-terms-1";

    public const string MarketingVersion = "synthetic-marketing-1";

    public const string TermsVersionSetting = "Identity:Consent:TermsVersion";

    public const string MarketingVersionSetting = "Identity:Consent:MarketingVersion";

    /// <summary>
    /// For the I01 tests that race N concurrent activations of one account at the database (the token and account row
    /// locks must let exactly one win): a fresh, unshared admission gate per handler, so all N contenders still reach the
    /// row locks. Production shares one gate per process, which refuses all but two per account before the database;
    /// that bound is tested over HTTP (I04-SEC-01, AccountAdmissionTests PC-5b and PC-5R).
    /// </summary>
    public static void UnboundedAdmission(IServiceCollection services) => services.AddTransient<AccountAdmission>();

    public static IdentityHarness Create(IDatabaseEndpoints db, bool withTokenKeys = true, bool withKeyDirectory = true,
        string? keyDirectory = null, IDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        var ownsKeyDirectory = keyDirectory is null;
        keyDirectory ??= Directory.CreateTempSubdirectory("docrelay-dp-").FullName;
        var values = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ControlPlaneServiceCollectionExtensions.ControlConnectionStringName}"] = db.ControlConnectionString,
            [TermsVersionSetting] = TermsVersion,
            [MarketingVersionSetting] = MarketingVersion,
        };
        if (withTokenKeys)
        {
            values[$"{VerificationTokenKeyOptions.SectionName}:ActiveKeyVersion"] = "1";
            values[$"{VerificationTokenKeyOptions.SectionName}:Keys:1"] = NewKey();
        }

        if (withKeyDirectory)
        {
            values[$"{OutboundProtectionOptions.SectionName}:KeyDirectory"] = keyDirectory;
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var hasher = new CountingPasswordHasher();
        var logs = new EventCapture();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddSingleton<TimeProvider>(clock);
        new IdentityModule().AddServices(services, configuration);
        PasswordHashStatementGuard.Install(services);
        services.AddDocRelayCqrs();
        // Every host supplies a cursor protector (the API its Data Protection one, the Worker NoCursorProtector); this
        // module-only composition has no HTTP edge, so none of its paged lists is reachable here (I04 listSessions).
        services.TryAddSingleton<ICursorProtector, NoCursors>();
        services.Replace(ServiceDescriptor.Singleton<IPasswordHasher<DocRelayUser>>(hasher));
        var time = new VerificationTime();
        services.AddSingleton(time);
        services.AddScoped<DatabaseVerificationClock>();
        services.Replace(ServiceDescriptor.Scoped<IVerificationClock, TestVerificationClock>());
        configure?.Invoke(services);
        return new IdentityHarness(services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }),
            db, keyDirectory, ownsKeyDirectory, clock, hasher, logs, time);
    }

    /// <summary>Each command in its own DI scope, like one HTTP request.</summary>
    public async Task<Result<Acknowledgement>> SendAsync(ICommand<Acknowledgement> command)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(command, TestContext.Current.CancellationToken);
    }

    public Task<Result<Acknowledgement>> RegisterAsync(string email, string locale = "en") => SendAsync(new RegisterCommand(email, locale));

    public Task<Result<Acknowledgement>> VerifyAsync(
        string token, string displayName = "Synthetic Owner", string password = "owner chosen password",
        bool? acceptTerms = true, string? termsVersion = TermsVersion, string? locale = "en",
        bool? marketingConsent = null, string? marketingConsentVersion = null) =>
        SendAsync(new VerifyEmailCommand(token, displayName, password, acceptTerms, termsVersion, locale, marketingConsent, marketingConsentVersion));

    public Task<Result<Acknowledgement>> ResendAsync(string email, string? locale = null) => SendAsync(new ResendVerificationCommand(email, locale));

    /// <summary>
    /// Runs <paramref name="work"/> with the scope's services inside one unscoped control-plane transaction that always
    /// rolls back (framework-level probes: nothing they attempt may persist).
    /// </summary>
    public async Task InRolledBackTransactionAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = _services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async _ =>
        {
            await work(scope.ServiceProvider);
            return TransactionOutcome.Rollback(true);
        }, TestContext.Current.CancellationToken);
    }

    public OutboundMessageProtector Protector => _services.GetRequiredService<OutboundMessageProtector>();

    /// <summary>The raw tokens of the user's queued messages, oldest first (decrypted with each row's binding, test only).</summary>
    public async Task<List<string>> QueuedTokensAsync(string email)
    {
        var rows = await QueuedMessagesAsync(email);
        return rows.Select(r => Protector.Unprotect(r.Binding, r.Payload).Token).ToList();
    }

    public async Task<List<(OutboundBinding Binding, byte[] Payload, Guid UserId)>> QueuedMessagesAsync(string email)
    {
        await using var connection = new NpgsqlConnection(Db.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT o.id, o.kind, o.recipient_email, o.locale, o.expires_at, o.payload, o.user_id
            FROM identity.outbound_messages o JOIN identity.users u ON u.id = o.user_id
            WHERE u.normalized_email = upper($1) ORDER BY o.created_at, o.id
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = email });
        var rows = new List<(OutboundBinding, byte[], Guid)>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add((new OutboundBinding(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4)), reader.GetFieldValue<byte[]>(5), reader.GetGuid(6)));
        }

        return rows;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (!_ownsKeyDirectory)
        {
            return;
        }

        try
        {
            Directory.Delete(KeyDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Fault injection: the request failed because of the injected database error (directly or wrapped by EF Core).</summary>
internal static class SyntheticFailure
{
    public static async Task AssertCausedByAsync(Func<Task> action)
    {
        var thrown = await Assert.ThrowsAnyAsync<Exception>(action);
        var cause = thrown;
        while (cause is not null and not PostgresException)
        {
            cause = cause.InnerException;
        }

        Assert.True(cause is PostgresException { MessageText: "synthetic failure" }, $"Not the injected failure: {thrown.GetType().Name}");
    }
}

/// <summary>Administrator queries on the isolated database (test assertions only).</summary>
internal static class Admin
{
    public static async Task<List<T>> ColumnAsync<T>(IDatabaseEndpoints db, string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var result = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            result.Add(reader.IsDBNull(0) ? default! : reader.GetFieldValue<T>(0));
        }

        return result;
    }

    public static async Task<T> ScalarAsync<T>(IDatabaseEndpoints db, string sql, params object[] values) => (await ColumnAsync<T>(db, sql, values)).Single();

    public static async Task ExecAsync(IDatabaseEndpoints db, string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public static Task<long> CountAsync(IDatabaseEndpoints db, string table) => ScalarAsync<long>(db, $"SELECT count(*) FROM {table}");

    /// <summary>Rows in every application table outside the identity schema (no session, workspace or trial side effects).</summary>
    /// <summary>
    /// Rows in every table outside Identity. The reviewed global reference tables (B01's seeded billing catalogue,
    /// <see cref="Database.CatalogInvariants.GlobalTablesWithoutRls"/>, read-only for every runtime role) are not data a flow
    /// writes and are excluded; every tenant table still counts.
    /// </summary>
    public static Task<long> RowsOutsideIdentityAsync(IDatabaseEndpoints db) => ScalarAsync<long>(db, """
        SELECT coalesce(sum((xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I.%I', n.nspname, c.relname), false, true, '')))[1]::text::bigint), 0)::bigint
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind = 'r' AND n.nspname NOT IN ('identity', 'pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_%'
          AND c.relname <> '__ef_migrations_history' AND NOT (n.nspname || '.' || c.relname = ANY ($1))
        """, (object)Database.CatalogInvariants.GlobalTablesWithoutRls.ToArray());
}

/// <summary>The module-only composition's cursor protector: no cursor is ever issued or accepted.</summary>
internal sealed class NoCursors : ICursorProtector
{
    public string Protect(CursorBinding binding, KeysetPosition position) =>
        throw new InvalidOperationException("No paged list is reachable in the module-only composition.");

    public bool TryUnprotect(string cursor, CursorBinding expected, out KeysetPosition position)
    {
        position = default;
        return false;
    }
}
