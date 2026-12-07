using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The commit-time proof that an executor commits its own transaction (ADR-015 A4.6). A random token is stored in a
/// transaction-local setting by the statement the transaction already sends when it begins, and the commit probe fails
/// unless the setting still holds that token. Work that ended or replaced the transaction behind the executor (a raw
/// ROLLBACK or COMMIT followed by BEGIN, RESET ALL) loses the setting, so PostgreSQL discards the COMMIT.
/// The token is not a secret and is not derived from a tenant, user or request. The check runs on commit paths only.
/// </summary>
internal static class TransactionOwnership
{
    internal const string Setting = "app.transaction_owner";

    /// <summary>Establishes the token for a transaction that sends no other statement when it begins.</summary>
    internal const string EstablishSql = "SELECT set_config('" + Setting + "', $1, true)";

    /// <summary>Division by zero unless the setting still holds the token. It allocates no transaction id.</summary>
    internal static string ProbeSql => Mutation.Is("probe-allocates-xid")
        ? "SELECT (txid_current() * 0)::int + 1 / (current_setting('" + Setting + "', true) IS NOT DISTINCT FROM $1)::int"
        : "SELECT 1 / (current_setting('" + Setting + "', true) IS NOT DISTINCT FROM $1)::int";

    /// <summary>The SQLSTATE the failing probe raises.</summary>
    internal const string ViolationSqlState = PostgresErrorCodes.DivisionByZero;

    internal static string NewToken() => Guid.NewGuid().ToString("N");
}
