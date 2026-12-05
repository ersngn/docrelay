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
/// Error details and parameter logging are forced off so tenant data never reaches exceptions or logs. The settings
/// and the check itself are applied by the shared <see cref="RoleVerifyingDataSource"/> (P1-C).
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

    private static readonly RoleVerifyingDataSource.Verification Verification = new(
        DatabaseRoles.Runtime,
        RoleCheckSql,
        $"Runtime database credentials must belong to the non-owner role '{DatabaseRoles.Runtime}' without SUPERUSER, " +
        "BYPASSRLS, role memberships or a preset workspace setting; refusing to open tenant connections (fail closed).");

    private RuntimeDataSource(NpgsqlDataSource dataSource, DataSourceLimits limits)
    {
        DataSource = dataSource;
        Limits = limits;
    }

    internal NpgsqlDataSource DataSource { get; }

    /// <summary>The limits this data source was built with; the executor takes the commit bound from them.</summary>
    internal DataSourceLimits Limits { get; }

    public static RuntimeDataSource Create(string connectionString) =>
        Create(connectionString, DataSourceLimits.Pinned(HostDatabaseLimits.Api.RuntimePoolSize));

    /// <summary>The registration passes the pinned limits with its host's pool size; only tests pass other limits.</summary>
    internal static RuntimeDataSource Create(string connectionString, DataSourceLimits limits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return new RuntimeDataSource(RoleVerifyingDataSource.Build(connectionString, Verification, limits), limits);
    }

    internal static NpgsqlConnectionStringBuilder EffectiveSettings(RuntimeDataSource source) =>
        new(source.DataSource.ConnectionString);

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();
}
