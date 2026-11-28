using DocRelay.Migrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Usage: ConnectionStrings__DocRelayMigrator="Host=...;Username=docrelay_migrator;..." dotnet run --project src/Hosts/DocRelay.Migrator
// Exit codes: 0 success, 1 migration failure, 2 configuration error. The connection string is never logged.
var builder = Host.CreateApplicationBuilder(args);
using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DocRelay.Migrator");

var connectionString = builder.Configuration.GetConnectionString(MigrationRunner.ConnectionStringName);
if (string.IsNullOrWhiteSpace(connectionString))
{
    MigratorLog.MissingConnectionString(logger, MigrationRunner.ConnectionStringName);
    return 2;
}

try
{
    await MigrationRunner.MigrateAllAsync(connectionString, logger, CancellationToken.None);
    return 0;
}
#pragma warning disable CA1031 // top-level job boundary: report and return a failing exit code
catch (Exception ex)
#pragma warning restore CA1031
{
    MigratorLog.MigrationFailed(logger, ex);
    return 1;
}

internal static partial class MigratorLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "ConnectionStrings:{Name} is not configured.")]
    public static partial void MissingConnectionString(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database migration failed.")]
    public static partial void MigrationFailed(ILogger logger, Exception exception);
}
