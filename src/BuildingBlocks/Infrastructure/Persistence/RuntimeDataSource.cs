using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The single pooled PostgreSQL data source used by API and Worker. Every new physical connection is
/// verified and refused (fail closed) unless:
/// <list type="bullet">
/// <item>the <b>login</b> role (<c>session_user</c>) is <c>docrelay_app</c> and has not switched role
/// (<c>current_user = session_user</c>), so privileged credentials cannot hide behind <c>Options=-c role=…</c>;</item>
/// <item>it is not SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB and is a member of no role (no
/// <c>SET ROLE</c> path to an owner);</item>
/// <item>it owns no schema, relation or the database (owners can disable RLS);</item>
/// <item><c>app.workspace_id</c> has no session default (a role/connection default would survive the
/// pool reset and turn "no scope" into "some tenant").</item>
/// </list>
/// Error details and parameter logging are forced off so tenant data never reaches exceptions or logs.
/// The raw data source is internal: modules reach the database only through tenant DbContexts.
/// </summary>
public sealed class RuntimeDataSource : IAsyncDisposable, IDisposable
{
    internal const string RoleCheckSql = """
        SELECT session_user = $1 AND current_user = session_user
           AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member = r.oid OR m.roleid = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname = current_database() AND d.datdba = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspowner = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.relowner = r.oid)
           AND coalesce(current_setting('app.workspace_id', true), '') = ''
        FROM pg_catalog.pg_roles r WHERE r.rolname = session_user
        """;

    private RuntimeDataSource(NpgsqlDataSource dataSource) => DataSource = dataSource;

    internal NpgsqlDataSource DataSource { get; }

    public static RuntimeDataSource Create(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var settings = builder.ConnectionStringBuilder;
        // Ambient System.Transactions must not open connections outside the scoped-transaction model.
        settings.Enlist = false;
        // Pooled connections are reset (DISCARD ALL) when reused, so no session state crosses tenants.
        settings.NoResetOnClose = false;
        // Multiplexing shares physical connections between commands; incompatible with per-transaction scope.
        settings.Multiplexing = false;
        // Constraint/error details can contain row values (PII); never surface them.
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        builder.UsePhysicalConnectionInitializer(VerifyRole, VerifyRoleAsync);
        return new RuntimeDataSource(builder.Build());
    }

    internal static NpgsqlConnectionStringBuilder EffectiveSettings(RuntimeDataSource source) =>
        new(source.DataSource.ConnectionString);

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();

    private static void VerifyRole(NpgsqlConnection connection)
    {
        using var command = CreateCheck(connection);
        ThrowUnlessVerified(command.ExecuteScalar());
    }

    private static async Task VerifyRoleAsync(NpgsqlConnection connection)
    {
        await using var command = CreateCheck(connection);
        ThrowUnlessVerified(await command.ExecuteScalarAsync().ConfigureAwait(false));
    }

    private static NpgsqlCommand CreateCheck(NpgsqlConnection connection)
    {
        var command = new NpgsqlCommand(RoleCheckSql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
        return command;
    }

    private static void ThrowUnlessVerified(object? verified)
    {
        if (verified is not true)
        {
            throw new InvalidOperationException(
                $"Runtime database credentials must belong to the non-owner role '{DatabaseRoles.Runtime}' without SUPERUSER, " +
                "BYPASSRLS, role memberships or a preset workspace setting; refusing to open tenant connections (fail closed).");
        }
    }
}
