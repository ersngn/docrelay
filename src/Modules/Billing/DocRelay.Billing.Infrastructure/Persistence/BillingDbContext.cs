using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>billing</c> schema. Tenant rows, their composite keys and RLS migrations arrive with
/// the module's own stories (use <see cref="TenantMigrationBuilderExtensions"/>).
/// </summary>
public sealed class BillingDbContext(DbContextOptions<BillingDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "billing";

    public override string Schema => SchemaName;
}
