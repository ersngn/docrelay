using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The pooled data source of the <c>docrelay_mailer</c> role (ADR-015 §2, §8; Amendment A7), used only by the Worker's
/// Identity email relay. Every new physical connection is refused (fail closed) unless the login role is exactly
/// <c>docrelay_mailer</c> without a role switch, has none of SUPERUSER, BYPASSRLS, CREATEROLE or CREATEDB, has no role
/// membership in either direction, owns nothing, and has neither <c>app.workspace_id</c> nor <c>app.user_id</c> preset.
/// Error details and parameter logging are forced off. It exposes no transaction API: the relay runs single autocommit
/// statements only (the F04 scheduler pattern).
/// </summary>
public sealed class MailerDataSource : IAsyncDisposable, IDisposable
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
        DatabaseRoles.Mailer,
        RoleCheckSql,
        $"Mailer credentials must belong to the restricted role '{DatabaseRoles.Mailer}' without elevated attributes, " +
        "memberships, ownership or preset settings; refusing to open mailer connections (fail closed).");

    private MailerDataSource(NpgsqlDataSource dataSource, DataSourceLimits limits)
    {
        DataSource = dataSource;
        Limits = limits;
    }

    /// <summary>Configuration key of the mailer's connection string (Worker only).</summary>
    public const string ConnectionStringName = "DocRelayMailer";

    internal NpgsqlDataSource DataSource { get; }

    internal DataSourceLimits Limits { get; }

    public static MailerDataSource Create(string connectionString) =>
        Create(connectionString, DataSourceLimits.Pinned(HostDatabaseLimits.MailerPoolSize));

    internal static MailerDataSource Create(string connectionString, DataSourceLimits limits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return new MailerDataSource(RoleVerifyingDataSource.Build(connectionString, Verification, limits), limits);
    }

    /// <summary>One pooled connection for one statement; the caller disposes it.</summary>
    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        DataSource.OpenConnectionAsync(cancellationToken);

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();
}
