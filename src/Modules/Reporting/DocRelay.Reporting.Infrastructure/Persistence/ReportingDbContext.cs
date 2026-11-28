using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Reporting.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>reporting</c> schema. Tenant rows, their composite keys and RLS migrations arrive with
/// the module's own stories (use <see cref="TenantMigrationBuilderExtensions"/>).
/// </summary>
public sealed class ReportingDbContext(DbContextOptions<ReportingDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "reporting";

    public override string Schema => SchemaName;
}
