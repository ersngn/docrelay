using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// The pooled data source of the <c>docrelay_control</c> role (ADR-015 §2). Every new physical connection is refused
/// (fail closed) unless the login role is exactly <c>docrelay_control</c> without a role switch, has none of
/// SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB, has no role membership in either direction, owns nothing, and has
/// <b>neither</b> <c>app.workspace_id</c> nor <c>app.user_id</c> preset (a default would survive pool resets). Error
/// details and parameter logging are forced off so identity data never reaches exceptions or logs.
/// </summary>
public sealed class ControlPlaneDataSource : IAsyncDisposable, IDisposable
{
    internal const string RoleCheckSql = """
        SELECT session_user = $1 AND current_user = session_user
           AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member = r.oid OR m.roleid = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname = current_database() AND d.datdba = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspowner = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.relowner = r.oid)
           AND coalesce(current_setting('app.workspace_id', true), '') = ''
           AND coalesce(current_setting('app.user_id', true), '') = ''
        FROM pg_catalog.pg_roles r WHERE r.rolname = session_user
        """;

    private ControlPlaneDataSource(NpgsqlDataSource dataSource) => DataSource = dataSource;

    internal NpgsqlDataSource DataSource { get; }

    public static ControlPlaneDataSource Create(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var settings = builder.ConnectionStringBuilder;
        settings.Enlist = false;
        settings.NoResetOnClose = false; // DISCARD ALL on reuse: no session state crosses requests
        settings.Multiplexing = false;
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        builder.UsePhysicalConnectionInitializer(Verify, VerifyAsync);
        return new ControlPlaneDataSource(builder.Build());
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();

    private static void Verify(NpgsqlConnection connection)
    {
        using var command = Check(connection);
        ThrowUnlessVerified(command.ExecuteScalar());
    }

    private static async Task VerifyAsync(NpgsqlConnection connection)
    {
        await using var command = Check(connection);
        ThrowUnlessVerified(await command.ExecuteScalarAsync().ConfigureAwait(false));
    }

    private static NpgsqlCommand Check(NpgsqlConnection connection)
    {
        var command = new NpgsqlCommand(RoleCheckSql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Control });
        return command;
    }

    private static void ThrowUnlessVerified(object? verified)
    {
        if (verified is not true)
        {
            throw new InvalidOperationException(
                $"Control-plane database credentials must belong to the non-owner role '{DatabaseRoles.Control}' without SUPERUSER, " +
                "BYPASSRLS, role memberships or a preset app.workspace_id / app.user_id; refusing to open connections (fail closed).");
        }
    }
}
