using System.Linq.Expressions;
using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Module DbContext for tenant data. Layers, outermost first (Database Design §02, defense in depth):
/// <list type="number">
/// <item>EF query filter on every <see cref="ITenantRow"/> (convenience; can be bypassed).</item>
/// <item>Write guard: new rows must carry the scoped workspace; WorkspaceId is immutable.</item>
/// <item><see cref="TenantScopeInterceptor"/>: every command runs in a transaction that set
/// <c>app.workspace_id</c> transaction-locally; no scope means no command.</item>
/// <item>PostgreSQL RLS (<c>tenant_scope</c>, ENABLE + FORCE) for a non-owner, NOBYPASSRLS runtime role
/// — the boundary that holds even if all of the above are bypassed.</item>
/// </list>
/// </summary>
public abstract class TenantDbContext(DbContextOptions options, IWorkspaceScope workspaceScope) : ModuleDbContext(options)
{
    private readonly IWorkspaceScope _workspaceScope = workspaceScope ?? throw new ArgumentNullException(nameof(workspaceScope));

    /// <summary>
    /// Read per query by the EF filter (parameterised per context instance). <see cref="Guid.Empty"/>
    /// when there is no scope, which matches no row.
    /// </summary>
    protected Guid CurrentWorkspaceId => _workspaceScope.WorkspaceId ?? Guid.Empty;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            var clrType = entityType.ClrType;
            var isTenantRow = typeof(ITenantRow).IsAssignableFrom(clrType);
            if (!isTenantRow)
            {
                if (entityType.FindProperty(nameof(ITenantRow.WorkspaceId)) is not null)
                {
                    throw new InvalidOperationException(
                        $"{clrType.Name} has a WorkspaceId but does not implement {nameof(ITenantRow)}; tenant rows must be filtered.");
                }

                continue;
            }

            var entity = modelBuilder.Entity(clrType);
            entity.Property(nameof(ITenantRow.WorkspaceId)).HasColumnName(TenantSql.WorkspaceIdColumn).IsRequired();

            var row = Expression.Parameter(clrType, "row");
            var filter = Expression.Lambda(
                Expression.Equal(
                    Expression.Property(row, nameof(ITenantRow.WorkspaceId)),
                    Expression.Property(Expression.Constant(this), nameof(CurrentWorkspaceId))),
                row);
            entity.HasQueryFilter(filter);
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardTenantWrites();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        GuardTenantWrites();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void GuardTenantWrites()
    {
        foreach (var entry in ChangeTracker.Entries<ITenantRow>())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }

            var scoped = _workspaceScope.WorkspaceId
                ?? throw new InvalidOperationException("Tenant rows cannot be written without a verified workspace scope.");

            if (entry.State == EntityState.Added && entry.Entity.WorkspaceId != scoped)
            {
                throw new InvalidOperationException(
                    $"{entry.Metadata.ClrType.Name} must be created in the scoped workspace; cross-workspace writes are not allowed.");
            }

            if (entry.State == EntityState.Modified && IsWorkspaceIdModified(entry))
            {
                throw new InvalidOperationException($"{entry.Metadata.ClrType.Name}.WorkspaceId is immutable.");
            }
        }
    }

    private static bool IsWorkspaceIdModified(EntityEntry<ITenantRow> entry)
    {
        var property = entry.Property(nameof(ITenantRow.WorkspaceId));
        return property.IsModified && !Equals(property.OriginalValue, property.CurrentValue);
    }
}
