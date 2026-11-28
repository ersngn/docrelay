using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// One place that configures Npgsql for a module context, so runtime, Migrator and design time agree
/// on the per-module migrations history table (<c>&lt;schema&gt;.__ef_migrations_history</c>).
/// Provider retries are deliberately not enabled: a retried statement could leave the scoped
/// transaction; if enabled later, the whole tenant transaction must run inside the execution strategy.
/// </summary>
public static class ModuleDbContextOptions
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static DbContextOptionsBuilder UseModuleNpgsql(this DbContextOptionsBuilder builder, DbDataSource dataSource, string schema)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseNpgsql(dataSource, npgsql => Configure(npgsql, schema));
    }

    public static DbContextOptionsBuilder UseModuleNpgsql(this DbContextOptionsBuilder builder, string connectionString, string schema)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseNpgsql(connectionString, npgsql => Configure(npgsql, schema));
    }

    public static DbContextOptionsBuilder<TContext> UseModuleNpgsql<TContext>(
        this DbContextOptionsBuilder<TContext> builder, string connectionString, string schema)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)((DbContextOptionsBuilder)builder).UseModuleNpgsql(connectionString, schema);

    public static DbContextOptionsBuilder<TContext> UseModuleNpgsql<TContext>(
        this DbContextOptionsBuilder<TContext> builder, DbDataSource dataSource, string schema)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)((DbContextOptionsBuilder)builder).UseModuleNpgsql(dataSource, schema);

    private static void Configure(NpgsqlDbContextOptionsBuilder npgsql, string schema)
    {
        _ = TenantSql.Identifier(schema);
        npgsql.MigrationsHistoryTable(MigrationsHistoryTable, schema);
    }
}
