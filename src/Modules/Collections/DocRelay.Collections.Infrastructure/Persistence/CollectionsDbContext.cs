using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Collections.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>collections</c> schema. Tenant rows, their composite keys and RLS migrations arrive with
/// the module's own stories (use <see cref="TenantMigrationBuilderExtensions"/>).
/// </summary>
public sealed class CollectionsDbContext(DbContextOptions<CollectionsDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "collections";

    public override string Schema => SchemaName;
}
