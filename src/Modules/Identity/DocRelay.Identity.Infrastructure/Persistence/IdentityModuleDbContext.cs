using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>identity</c> schema. Identity is control-plane data with its own access policy
/// (CLAUDE.md); it is not tenant-filtered and has no runtime registration until its story (I01).
/// </summary>
public sealed class IdentityModuleDbContext(DbContextOptions<IdentityModuleDbContext> options) : ModuleDbContext(options)
{
    public const string SchemaName = "identity";

    public override string Schema => SchemaName;
}
