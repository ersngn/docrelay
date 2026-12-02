using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>The connection strings a test needs (the shared fixture database or an isolated one).</summary>
public interface IDatabaseEndpoints
{
    string AdminConnectionString { get; }

    string MigratorConnectionString { get; }

    string RuntimeConnectionString { get; }

    string SchedulerConnectionString { get; }

    /// <summary>The <c>docrelay_control</c> login (I01-T01): global Identity accounts only.</summary>
    string ControlConnectionString { get; }

    /// <summary>The <c>docrelay_mailer</c> login: <c>identity.outbound_messages</c> delivery columns only.</summary>
    string MailerConnectionString { get; }
}

/// <summary>
/// A private PostgreSQL database on the shared test server (D01 test infrastructure reliability). Messaging test
/// classes create one in <c>IAsyncLifetime.InitializeAsync</c>; xUnit creates a new class instance for every test,
/// so each TEST gets its own database.
/// <para><b>Why.</b> The dispatch queue is deliberately GLOBAL (ADR-016): a claim leases eligible pointers of every
/// workspace in the database. A test then sees only its own pointers, whatever other tests (now or later, in any
/// collection) leave in the shared fixture database. Two contexts sharing one database interfering was reproduced
/// deterministically; the historical failures themselves were a clock effect (see DatabaseAlignedClock). Production
/// claim semantics are unchanged.</para>
/// <para><b>How.</b> A copy of the template that <see cref="PostgresFixture"/> builds once at startup (bootstrap, all
/// migrations, probe schema; no tests running yet), plus exactly the bootstrap's DATABASE-level grants (a template
/// does not copy database ACLs). Nothing cluster-wide (roles, memberships, role settings) is touched here, so it
/// cannot interfere with tests that deliberately create role drift. Same roles and credentials as the fixture.
/// Dropped (WITH FORCE) on disposal.</para>
/// </summary>
public sealed class IsolatedDatabase : IDatabaseEndpoints, IAsyncDisposable
{
    private static readonly SemaphoreSlim CreateGate = new(1, 1);
    private readonly PostgresFixture _fixture;

    private IsolatedDatabase(PostgresFixture fixture, string name)
    {
        _fixture = fixture;
        Name = name;
    }

    public string Name { get; }

    public string AdminConnectionString => PostgresFixture.ForDatabase(_fixture.AdminConnectionString, Name);

    public string MigratorConnectionString => PostgresFixture.ForDatabase(_fixture.MigratorConnectionString, Name);

    public string RuntimeConnectionString => PostgresFixture.ForDatabase(_fixture.RuntimeConnectionString, Name);

    public string SchedulerConnectionString => PostgresFixture.ForDatabase(_fixture.SchedulerConnectionString, Name);

    public string ControlConnectionString => PostgresFixture.ForDatabase(_fixture.ControlConnectionString, Name);

    public string MailerConnectionString => PostgresFixture.ForDatabase(_fixture.MailerConnectionString, Name);

    public static Task<IsolatedDatabase> CreateAsync(PostgresFixture fixture, string owner) => CreateAsync(fixture, owner, afterCreate: null);

    /// <param name="afterCreate">Regression tests only: runs after CREATE DATABASE, before the grants (simulates a
    /// setup failure).</param>
    internal static async Task<IsolatedDatabase> CreateAsync(PostgresFixture fixture, string owner, Func<IsolatedDatabase, Task>? afterCreate)
    {
        // "iso_" + at most 20 letters/digits + "_" + 32 hex digits: at most 57 characters (PostgreSQL allows 63).
        var slug = new string(owner.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(20).ToArray());
        var database = new IsolatedDatabase(fixture, $"iso_{slug}_{Guid.NewGuid():N}");

        // CREATE DATABASE … TEMPLATE needs the template to be unused; creations are serialized in this process.
        await CreateGate.WaitAsync();
        try
        {
            await using var connection = new NpgsqlConnection(fixture.AdminConnectionString);
            await connection.OpenAsync();
#pragma warning disable CA2100 // identifiers are generated here (letters, digits, underscore), never user input
            await using var create = new NpgsqlCommand($"CREATE DATABASE {database.Name} TEMPLATE {PostgresFixture.IsolationTemplate}", connection);
#pragma warning restore CA2100
            await create.ExecuteNonQueryAsync();
        }
        finally
        {
            CreateGate.Release();
        }

        try
        {
            if (afterCreate is not null)
            {
                await afterCreate(database);
            }

            await GrantDatabaseAccessAsync(database);
        }
        catch (Exception setupFailure)
        {
            // Created but not usable: drop only this database. The setup error is what surfaces.
            try
            {
                await database.DisposeAsync();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException($"Setting up isolated database {database.Name} failed, and dropping it failed too.", setupFailure, cleanupFailure);
            }

            throw;
        }

        return database;
    }

    /// <summary>Exactly the database-level statements of infra/db/bootstrap-roles.sql (a template copies objects,
    /// object grants and default privileges, but not the database ACL).</summary>
    private static async Task GrantDatabaseAccessAsync(IsolatedDatabase database)
    {
        await using (var admin = new NpgsqlConnection(database.AdminConnectionString))
        {
            await admin.OpenAsync();
#pragma warning disable CA2100 // fixed role constants and a generated database identifier
            await using var grants = new NpgsqlCommand($"""
                REVOKE ALL ON DATABASE {database.Name} FROM {DatabaseRoles.Runtime};
                GRANT CONNECT ON DATABASE {database.Name} TO {DatabaseRoles.Runtime};
                REVOKE ALL ON DATABASE {database.Name} FROM {DatabaseRoles.Scheduler};
                GRANT CONNECT ON DATABASE {database.Name} TO {DatabaseRoles.Scheduler};
                REVOKE ALL ON DATABASE {database.Name} FROM {DatabaseRoles.Control};
                GRANT CONNECT ON DATABASE {database.Name} TO {DatabaseRoles.Control};
                REVOKE ALL ON DATABASE {database.Name} FROM {DatabaseRoles.Mailer};
                GRANT CONNECT ON DATABASE {database.Name} TO {DatabaseRoles.Mailer};
                REVOKE ALL ON DATABASE {database.Name} FROM PUBLIC;
                GRANT CONNECT, CREATE ON DATABASE {database.Name} TO {DatabaseRoles.Migrator};
                """, admin);
#pragma warning restore CA2100
            await grants.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connectionString in new[] { AdminConnectionString, MigratorConnectionString, RuntimeConnectionString, SchedulerConnectionString, ControlConnectionString, MailerConnectionString })
        {
            NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
        }

        await using var connection = new NpgsqlConnection(_fixture.AdminConnectionString);
        await connection.OpenAsync(CancellationToken.None);
#pragma warning disable CA2100 // generated database identifier
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)", connection);
#pragma warning restore CA2100
        await drop.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
