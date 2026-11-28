namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Persistence row owned by one workspace. Mapped to a non-null <c>workspace_id</c> column, filtered by
/// <see cref="TenantDbContext"/> and protected by the <c>tenant_scope</c> RLS policy in the database.
/// </summary>
public interface ITenantRow
{
    Guid WorkspaceId { get; }
}
