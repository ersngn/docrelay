using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The one mechanism that builds a pooled PostgreSQL data source for a restricted role (P1-C; audit M9). The runtime,
/// control-plane and scheduler data sources are built here and nowhere else (an architecture test pins that), each with
/// its own <see cref="Verification"/>.
/// <list type="bullet">
/// <item><b>Forced connection settings</b>, whatever the connection string says (see <see cref="Build"/>).</item>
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

    /// <summary>
    /// MUTATION BRANCH ONLY (mutation/p1-c-role-verification; owner decision PC-2). Never merged. A test selects one
    /// deliberate defect here; <see cref="Build"/> reads it once, when the data source is built. Null = unmutated.
    /// </summary>
    internal static readonly AsyncLocal<string?> Mutant = new();

    private static Verification Mutate(Verification verification, string? mutant) => (mutant, verification.Role) switch
    {
        // the runtime source is wired to another role's name
        ("role-wiring", DatabaseRoles.Runtime) => verification with { Role = DatabaseRoles.Control },
        // one character of the control-plane refusal changes
        ("message", DatabaseRoles.Control) => verification with { Refusal = verification.Refusal.Replace("refusing", "refusing ", StringComparison.Ordinal) },
        // the scheduler is given the runtime statement (no user-setting check)
        ("scheduler-gets-runtime-sql", DatabaseRoles.Scheduler) => verification with { CheckSql = RuntimeDataSource.RoleCheckSql },
        // the runtime is given the control-plane statement (a stricter check)
        ("runtime-gets-control-sql", DatabaseRoles.Runtime) => verification with { CheckSql = ControlPlane.ControlPlaneDataSource.RoleCheckSql },
        _ => verification,
    };

    internal static NpgsqlDataSource Build(string connectionString, Verification verification)
    {
        var mutant = Mutant.Value;
        verification = Mutate(verification, mutant);
        var remembered = new int[1];
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var settings = builder.ConnectionStringBuilder;
        // Ambient System.Transactions must not open connections outside the scoped-transaction model.
        settings.Enlist = false;
        // Pooled connections are reset (DISCARD ALL) when reused, so no session state crosses tenants or requests.
        settings.NoResetOnClose = false;
        // Multiplexing shares physical connections between commands; incompatible with per-transaction scope.
        settings.Multiplexing = false;
        // Constraint/error details can contain row values (PII); never surface them.
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        builder.UsePhysicalConnectionInitializer(
            connection =>
            {
                if (mutant == "sync-unverified")
                {
                    return; // the synchronous initializer does nothing
                }

                using var command = CreateCheck(connection, verification);
                ThrowUnlessVerified(command.ExecuteScalar(), verification);
            },
            async connection =>
            {
                if (mutant == "remember" && Volatile.Read(ref remembered[0]) == 1)
                {
                    return; // a verification result is remembered for the data source
                }

                await using var command = CreateCheck(connection, verification);
                ThrowUnlessVerified(await command.ExecuteScalarAsync().ConfigureAwait(false), verification);
                Volatile.Write(ref remembered[0], 1);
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
