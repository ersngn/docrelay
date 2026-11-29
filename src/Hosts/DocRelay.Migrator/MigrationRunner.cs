using DocRelay.Access.Infrastructure.Persistence;
using DocRelay.Audit.Infrastructure.Persistence;
using DocRelay.Automation.Infrastructure.Persistence;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Collections.Infrastructure.Persistence;
using DocRelay.Contacts.Infrastructure.Persistence;
using DocRelay.Documents.Infrastructure.Persistence;
using DocRelay.Exports.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.Reporting.Infrastructure.Persistence;
using DocRelay.Templates.Infrastructure.Persistence;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.Migrator;

public sealed record ModuleMigration(string Module, string Schema, Func<string, DbContext> CreateContext);

public sealed record ModuleMigrationResult(string Module, IReadOnlyList<string> Applied);

/// <summary>
/// Applies every module's EF migrations, in a fixed order (control plane and workspace registry first),
/// using the migrator (DDL) role. Each module has its own schema and history table, so modules migrate
/// independently. Refuses to run as a superuser, a BYPASSRLS role or the runtime role.
/// </summary>
public static partial class MigrationRunner
{
    public const string ConnectionStringName = "DocRelayMigrator";

    public static IReadOnlyList<ModuleMigration> Modules { get; } =
    [
        Tenant<IdentityModuleDbContext>("Identity", IdentityModuleDbContext.SchemaName, (o, _) => new IdentityModuleDbContext(o)),
        Tenant<WorkspacesDbContext>("Workspaces", WorkspacesDbContext.SchemaName, (o, s) => new WorkspacesDbContext(o, s)),
        // Technical messaging schema (F04, ADR-016): after the registry it references.
        Tenant<BuildingBlocks.Infrastructure.Messaging.MessagingDbContext>("Messaging", BuildingBlocks.Infrastructure.Messaging.MessagingDbContext.SchemaName,
            (o, s) => new BuildingBlocks.Infrastructure.Messaging.MessagingDbContext(o, s)),
        Tenant<ContactsDbContext>("Contacts", ContactsDbContext.SchemaName, (o, s) => new ContactsDbContext(o, s)),
        Tenant<TemplatesDbContext>("Templates", TemplatesDbContext.SchemaName, (o, s) => new TemplatesDbContext(o, s)),
        Tenant<CollectionsDbContext>("Collections", CollectionsDbContext.SchemaName, (o, s) => new CollectionsDbContext(o, s)),
        Tenant<AccessDbContext>("Access", AccessDbContext.SchemaName, (o, s) => new AccessDbContext(o, s)),
        Tenant<DocumentsDbContext>("Documents", DocumentsDbContext.SchemaName, (o, s) => new DocumentsDbContext(o, s)),
        Tenant<AutomationDbContext>("Automation", AutomationDbContext.SchemaName, (o, s) => new AutomationDbContext(o, s)),
        Tenant<BillingDbContext>("Billing", BillingDbContext.SchemaName, (o, s) => new BillingDbContext(o, s)),
        Tenant<ExportsDbContext>("Exports", ExportsDbContext.SchemaName, (o, s) => new ExportsDbContext(o, s)),
        Tenant<AuditDbContext>("Audit", AuditDbContext.SchemaName, (o, s) => new AuditDbContext(o, s)),
        Tenant<ReportingDbContext>("Reporting", ReportingDbContext.SchemaName, (o, s) => new ReportingDbContext(o, s)),
    ];

    public static async Task<IReadOnlyList<ModuleMigrationResult>> MigrateAllAsync(
        string connectionString, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(logger);

        await VerifyMigratorRoleAsync(connectionString, cancellationToken).ConfigureAwait(false);

        var results = new List<ModuleMigrationResult>(Modules.Count);
        foreach (var module in Modules)
        {
            var db = module.CreateContext(connectionString);
            await using (db.ConfigureAwait(false))
            {
                var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                LogModuleMigrated(logger, module.Module, module.Schema, pending.Count);
                results.Add(new ModuleMigrationResult(module.Module, pending));
            }
        }

        return results;
    }

    /// <summary>Fails closed unless connected as a non-superuser, non-BYPASSRLS role other than the runtime role.</summary>
    public static async Task VerifyMigratorRoleAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            // session_user is the login role; current_user = session_user rules out "-c role=…" disguises.
            var command = new NpgsqlCommand("""
                SELECT session_user = $1 AND current_user = session_user AND NOT r.rolsuper AND NOT r.rolbypassrls
                FROM pg_catalog.pg_roles r WHERE r.rolname = session_user
                """, connection);
            await using (command.ConfigureAwait(false))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Migrator });
                if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                {
                    throw new InvalidOperationException(
                        $"Migrations must run as the dedicated DDL role ('{DatabaseRoles.Migrator}') without SUPERUSER or BYPASSRLS; " +
                        "superuser, administrator and runtime credentials are refused.");
                }
            }
        }
    }

    private static ModuleMigration Tenant<TContext>(string module, string schema, Func<DbContextOptions<TContext>, IWorkspaceScope, TContext> create)
        where TContext : ModuleDbContext =>
        new(module, schema, connectionString =>
        {
            var options = new DbContextOptionsBuilder<TContext>().UseModuleNpgsql(connectionString, schema);
            // Migrations never read tenant rows: an empty scope keeps the tenant filter closed.
            return create(options.Options, new WorkspaceScope());
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Module {Module} (schema {Schema}): {Count} migration(s) applied")]
    private static partial void LogModuleMigrated(ILogger logger, string module, string schema, int count);
}
