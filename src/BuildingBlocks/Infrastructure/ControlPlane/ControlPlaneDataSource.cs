using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.ControlPlane;

/// <summary>
/// The pooled data source of the <c>docrelay_control</c> role (ADR-015 §2). Every new physical connection is refused
/// (fail closed) unless the login role is exactly <c>docrelay_control</c> without a role switch, has none of
/// SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB, has no role membership in either direction, owns nothing, and has
/// <b>neither</b> <c>app.workspace_id</c> nor <c>app.user_id</c> preset (a default would survive pool resets). Error
/// details and parameter logging are forced off so identity data never reaches exceptions or logs. The settings and
/// the check itself are applied by the shared <see cref="RoleVerifyingDataSource"/> (P1-C).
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

    private static readonly RoleVerifyingDataSource.Verification Verification = new(
        DatabaseRoles.Control,
        RoleCheckSql,
        $"Control-plane database credentials must belong to the non-owner role '{DatabaseRoles.Control}' without SUPERUSER, " +
        "BYPASSRLS, role memberships or a preset app.workspace_id / app.user_id; refusing to open connections (fail closed).");

    private ControlPlaneDataSource(NpgsqlDataSource dataSource, DataSourceLimits limits)
    {
        DataSource = dataSource;
        Limits = limits;
    }

    internal NpgsqlDataSource DataSource { get; }

    /// <summary>The limits this data source was built with; the executor takes the commit bound from them.</summary>
    internal DataSourceLimits Limits { get; }

    public static ControlPlaneDataSource Create(string connectionString) =>
        Create(connectionString, DataSourceLimits.Pinned(HostDatabaseLimits.Api.ControlPoolSize));

    /// <summary>The registration passes the pinned limits with its host's pool size; only tests pass other limits.</summary>
    internal static ControlPlaneDataSource Create(string connectionString, DataSourceLimits limits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return new ControlPlaneDataSource(RoleVerifyingDataSource.Build(connectionString, Verification, limits), limits);
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();
}
