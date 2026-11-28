using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The single pooled PostgreSQL data source used by API and Worker. Every new physical connection is
/// checked: the login role must not be a superuser, must not have BYPASSRLS and must not own any
/// schema or relation (owners can disable RLS). Misconfigured credentials therefore fail closed
/// instead of silently bypassing row-level security.
/// </summary>
public sealed class RuntimeDataSource : IAsyncDisposable, IDisposable
{
    internal const string RoleCheckSql = """
        SELECT r.rolsuper, r.rolbypassrls,
               EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspowner = r.oid AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'),
               EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                       WHERE c.relowner = r.oid AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema')
        FROM pg_catalog.pg_roles r WHERE r.rolname = current_user
        """;

    private RuntimeDataSource(NpgsqlDataSource dataSource) => DataSource = dataSource;

    public NpgsqlDataSource DataSource { get; }

    public static RuntimeDataSource Create(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlDataSourceBuilder(connectionString);
        // Ambient System.Transactions must not open connections outside the scoped-transaction model.
        builder.ConnectionStringBuilder.Enlist = false;
        // Pooled connections are reset (DISCARD ALL) when reused, so no session state crosses tenants.
        builder.ConnectionStringBuilder.NoResetOnClose = false;
        builder.UsePhysicalConnectionInitializer(VerifyRole, VerifyRoleAsync);
        return new RuntimeDataSource(builder.Build());
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();

    private static void VerifyRole(NpgsqlConnection connection)
    {
        using var command = new NpgsqlCommand(RoleCheckSql, connection);
        using var reader = command.ExecuteReader();
        ThrowIfPrivileged(reader.Read(), reader);
    }

    private static async Task VerifyRoleAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(RoleCheckSql, connection);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        ThrowIfPrivileged(await reader.ReadAsync().ConfigureAwait(false), reader);
    }

    private static void ThrowIfPrivileged(bool found, NpgsqlDataReader reader)
    {
        if (!found)
        {
            throw new InvalidOperationException("Runtime role could not be verified (fail closed).");
        }

        if (reader.GetBoolean(0) || reader.GetBoolean(1) || reader.GetBoolean(2) || reader.GetBoolean(3))
        {
            throw new InvalidOperationException(
                "Runtime database credentials must belong to a non-owner role without SUPERUSER or BYPASSRLS " +
                $"(expected '{DatabaseRoles.Runtime}'); refusing to open tenant connections.");
        }
    }
}
