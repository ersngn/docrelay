using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Audit.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>audit</c> schema. Tenant rows, their composite keys and RLS migrations arrive with
/// the module's own stories, as versioned, hash-pinned migration scripts.
/// </summary>
public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "audit";

    public override string Schema => SchemaName;
}
