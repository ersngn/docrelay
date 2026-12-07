using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The one mechanism that builds a pooled PostgreSQL data source for a restricted role (P1-C; audit M9). The runtime,
/// control-plane and scheduler data sources are built here and nowhere else (an architecture test pins that), each with
/// its own <see cref="Verification"/>.
/// <list type="bullet">
/// <item><b>Forced connection settings</b>, whatever the connection string says (see <see cref="Build"/>): the five
/// safety flags, and the time limits and pool size of <see cref="DataSourceLimits"/> (P1-D.2). The server-side limits are
/// appended to the startup options after anything the connection string carries, so the later, forced value wins; the
/// role check below then runs under them like every statement.</item>
/// <item><b>Role check on every new physical connection</b>, on the synchronous and the asynchronous path: the role's own
/// reviewed statement runs with the role name as a bind parameter, and the connection is refused (fail closed) unless the
/// answer is true. An answer that is false, NULL or missing is refused alike; an error of the statement propagates. The
/// result is never remembered: role drift after start is seen by the next physical connection.</item>
/// <item><b>No shared state:</b> the provider may verify several new connections at once. Each call creates and disposes
/// its own command, and the initializers capture only the immutable <see cref="Verification"/>.</item>
/// </list>
/// The built data source belongs to the caller, which disposes it.
/// </summary>
internal static class RoleVerifyingDataSource
{
    /// <summary>
    /// What one data source verifies: the role name, its reviewed check statement (one of the <c>RoleCheckSql</c> constants,
    /// never composed) and the message of the refusal.
    /// </summary>
    internal sealed record Verification(string Role, string CheckSql, string Refusal);

    internal static NpgsqlDataSource Build(string connectionString, Verification verification, DataSourceLimits limits)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var settings = builder.ConnectionStringBuilder;
        // Bounded waits (P1-D.2): the provider gives up on a statement, on its own cancel request and on a pool slot.
        settings.CommandTimeout = DataSourceLimits.Seconds(limits.CommandTimeout);
        settings.CancellationTimeout = DataSourceLimits.Milliseconds(limits.CancellationTimeout);
        settings.Timeout = DataSourceLimits.Seconds(limits.ConnectTimeout);
        // Pooling stays on: without a pool neither the pool size nor the pool wait would bound anything.
        settings.Pooling = true;
        settings.MinPoolSize = 0;
        settings.MaxPoolSize = limits.MaxPoolSize;
        // Session defaults of the server, appended last: a value the connection string carries is overridden, and the
        // environment's default options are never consulted.
        var inInitializer = Mutation.Is("limits-in-initializer");
        if (Mutation.Is("options-first"))
        {
            settings.Options = $"{limits.StartupOptions} {settings.Options}";
        }
        else if (!inInitializer)
        {
            settings.Options = string.IsNullOrWhiteSpace(settings.Options) ? limits.StartupOptions : $"{settings.Options} {limits.StartupOptions}";
        }

        var set = $"SET statement_timeout = {DataSourceLimits.Milliseconds(limits.StatementTimeout)}; SET idle_in_transaction_session_timeout = {DataSourceLimits.Milliseconds(limits.IdleInTransactionTimeout)}; SET transaction_timeout = {DataSourceLimits.Milliseconds(limits.TransactionTimeout)}";
        // Ambient System.Transactions must not open connections outside the scoped-transaction model.
        settings.Enlist = false;
        // Pooled connections are reset (DISCARD ALL) when reused, so no session state crosses tenants or requests.
        settings.NoResetOnClose = Mutation.Is("no-reset-on-close");
        // Multiplexing shares physical connections between commands; incompatible with per-transaction scope.
        settings.Multiplexing = false;
        // Constraint/error details can contain row values (PII); never surface them.
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        builder.UsePhysicalConnectionInitializer(
            connection =>
            {
                if (inInitializer)
                {
#pragma warning disable CA2100
                    using var limit = new NpgsqlCommand(set, connection);
#pragma warning restore CA2100
                    limit.ExecuteNonQuery();
                }

                using var command = CreateCheck(connection, verification);
                ThrowUnlessVerified(command.ExecuteScalar(), verification);
            },
            async connection =>
            {
                if (inInitializer)
                {
#pragma warning disable CA2100
                    await using var limit = new NpgsqlCommand(set, connection);
#pragma warning restore CA2100
                    await limit.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                await using var command = CreateCheck(connection, verification);
                ThrowUnlessVerified(await command.ExecuteScalarAsync().ConfigureAwait(false), verification);
            });
        return builder.Build();
    }

    private static NpgsqlCommand CreateCheck(NpgsqlConnection connection, Verification verification)
    {
#pragma warning disable CA2100 // one of the three reviewed RoleCheckSql constants (RAW_SQL_INVENTORY RS-25); the role name is a bind parameter
        var command = new NpgsqlCommand(verification.CheckSql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = verification.Role });
        return command;
    }

    private static void ThrowUnlessVerified(object? verified, Verification verification)
    {
        if (verified is not true)
        {
            throw new InvalidOperationException(verification.Refusal);
        }
    }
}
