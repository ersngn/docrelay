using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Access.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>access</c> schema. Tenant rows, their composite keys and RLS migrations arrive with
/// the module's own stories, as versioned, hash-pinned migration scripts.
/// </summary>
public sealed class AccessDbContext(DbContextOptions<AccessDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "access";

    public override string Schema => SchemaName;
}
