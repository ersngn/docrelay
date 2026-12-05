using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Migrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using DocRelay.Tests.Shared;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(DocRelay.IntegrationTests.Database.PostgresFixture))]

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// One throwaway PostgreSQL container per test run (same image as infra/docker/compose.yaml), set up
/// exactly like a real environment: bootstrap-roles.sql as administrator, all module migrations via the
/// Migrator with the DDL role, then a test-only probe schema built with the production TenantSql
/// conventions. Tests connect as the runtime role. Docker is required: absence fails the run (CLAUDE.md).
/// All passwords are random per run; no data is real.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime, IDatabaseEndpoints
{
    public const string Image = "postgres:17.8-alpine";
    private const string Database = "docrelay";

    /// <summary>Built once at startup (before any test runs); copied per isolated test database.</summary>
    public const string IsolationTemplate = "docrelay_isolation_template";

    private PostgreSqlContainer _container = null!;

    private static PostgreSqlContainer BuildContainer() => new PostgreSqlBuilder(Image)
        .WithDatabase(Database)
        .WithUsername("docrelay_admin")
        .WithPassword(RandomSecret())
        .Build();

    public string AdminConnectionString { get; private set; } = "";

    public string MigratorConnectionString { get; private set; } = "";

    public string RuntimeConnectionString { get; private set; } = "";

    public string SchedulerConnectionString { get; private set; } = "";

    public string ControlConnectionString { get; private set; } = "";

    public string MailerConnectionString { get; private set; } = "";

    public IReadOnlyList<ModuleMigrationResult> FirstMigrationRun { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        // Only the identified transient Docker port-publication conflict is retried (tests/Shared).
        _container = await TransientPortPublicationRetry.StartAsync("PostgreSQL", BuildContainer, c => c.StartAsync());
        AdminConnectionString = _container.GetConnectionString();

        var migratorPassword = RandomSecret();
        var appPassword = RandomSecret();
        var schedulerPassword = RandomSecret();
        var controlPassword = RandomSecret();
        var mailerPassword = RandomSecret();
        await RunBootstrapAsync(migratorPassword, appPassword, schedulerPassword: schedulerPassword, controlPassword: controlPassword, mailerPassword: mailerPassword);

        MigratorConnectionString = WithCredentials(DatabaseRoles.Migrator, migratorPassword);
        RuntimeConnectionString = WithCredentials(DatabaseRoles.Runtime, appPassword);
        SchedulerConnectionString = WithCredentials(DatabaseRoles.Scheduler, schedulerPassword);
        ControlConnectionString = WithCredentials(DatabaseRoles.Control, controlPassword);
        MailerConnectionString = WithCredentials(DatabaseRoles.Mailer, mailerPassword);

        FirstMigrationRun = await MigrationRunner.MigrateAllAsync(MigratorConnectionString, NullLogger.Instance, CancellationToken.None);
        await ProbeSchema.CreateAsync(MigratorConnectionString);
        await CreateIsolationTemplateAsync();
    }

    /// <summary>
    /// The template for <see cref="IsolatedDatabase"/>: set up exactly like the main database (bootstrap with the
    /// existing passwords, all migrations, probe schema). It runs here, before any test, so the role-global parts of
    /// the bootstrap never run concurrently with tests that deliberately create role drift.
    /// </summary>
    private async Task CreateIsolationTemplateAsync()
    {
        await using (var connection = new NpgsqlConnection(AdminConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {IsolationTemplate}", connection);
            await create.ExecuteNonQueryAsync();
        }

        await RunBootstrapAsync(database: IsolationTemplate);
        await MigrationRunner.MigrateAllAsync(ForDatabase(MigratorConnectionString, IsolationTemplate), NullLogger.Instance, CancellationToken.None);
        await ProbeSchema.CreateAsync(ForDatabase(MigratorConnectionString, IsolationTemplate));

        // No pooled connection may keep the template open (CREATE DATABASE … TEMPLATE requires it unused).
        NpgsqlConnection.ClearAllPools();
    }

    public async ValueTask DisposeAsync()
    {
        // Null when the container never started (the start error is what xUnit reports).
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Runtime services exactly as API/Worker register them, plus the probe context.</summary>
    public ServiceProvider CreateRuntimeServices(Action<NpgsqlConnectionStringBuilder>? configure = null, Action<IServiceCollection>? services = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(RuntimeConnectionString);
        configure?.Invoke(builder);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = builder.ConnectionString,
            })
            .Build();

        var collection = new ServiceCollection();
        collection.AddSingleton(TestPools.From(builder)); // the pool size a test asks for (the data source forces its own)
        collection.AddDocRelayPersistence(configuration);
        collection.AddTenantDbContext<ProbeDbContext>(ProbeDbContext.SchemaName);
        services?.Invoke(collection);
        return collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    /// <summary>The same server and credentials on another database (scratch databases in migration tests).</summary>
    public static string ForDatabase(string connectionString, string? database) =>
        database is null ? connectionString : new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString;

    public string WithCredentials(string user, string secret)
    {
        var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Username = user };
        builder["Password"] = secret; // indexer form keeps the repo secret guard strict for assignments
        return builder.ConnectionString;
    }

    public static string RandomSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    /// <summary>Runs infra/db/bootstrap-roles.sql as administrator; null passwords leave them unchanged.</summary>
    public async Task RunBootstrapAsync(string? migratorPassword = null, string? appPassword = null, string? database = null, string? schedulerPassword = null,
        string? controlPassword = null, string? mailerPassword = null)
    {
        migratorPassword ??= "";
        appPassword ??= "";
        schedulerPassword ??= "";
        controlPassword ??= "";
        mailerPassword ??= "";
        var script = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "infra", "db", "bootstrap-roles.sql"));
        await using var connection = new NpgsqlConnection(ForDatabase(AdminConnectionString, database));
        await connection.OpenAsync();
        await using (var set = new NpgsqlCommand(
            "SELECT set_config('docrelay.migrator_password', $1, false), set_config('docrelay.app_password', $2, false), set_config('docrelay.scheduler_password', $3, false), " +
            "set_config('docrelay.control_password', $4, false), set_config('docrelay.mailer_password', $5, false)", connection))
        {
            set.Parameters.Add(new NpgsqlParameter { Value = migratorPassword });
            set.Parameters.Add(new NpgsqlParameter { Value = appPassword });
            set.Parameters.Add(new NpgsqlParameter { Value = schedulerPassword });
            set.Parameters.Add(new NpgsqlParameter { Value = controlPassword });
            set.Parameters.Add(new NpgsqlParameter { Value = mailerPassword });
            await set.ExecuteNonQueryAsync();
        }

        await using var bootstrap = new NpgsqlCommand(script, connection);
        await bootstrap.ExecuteNonQueryAsync();
    }

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
