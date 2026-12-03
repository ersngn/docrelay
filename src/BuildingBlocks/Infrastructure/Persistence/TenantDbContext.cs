using System.Linq.Expressions;
using DocRelay.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Module DbContext for tenant data. Layers, outermost first (Database Design §02, defense in depth):
/// <list type="number">
/// <item>Named EF query filter <see cref="TenantFilterName"/> on every <see cref="ITenantRow"/> root type
/// (convenience; can be bypassed).</item>
/// <item>Write guard for tracked entities: every added, modified or deleted row must belong to the
/// scoped workspace, and WorkspaceId never changes. Bulk <c>ExecuteUpdate/Delete</c> are covered by RLS.</item>
/// <item><see cref="TenantScopeInterceptor"/>: every command runs in a transaction that set
/// <c>app.workspace_id</c> transaction-locally; no scope means no command. SaveChanges always opens one.</item>
/// <item>PostgreSQL RLS (<c>tenant_scope</c>, ENABLE + FORCE) for a non-owner, NOBYPASSRLS runtime role —
/// the boundary that holds even if all of the above are bypassed.</item>
/// </list>
/// Do not register tenant contexts with DbContext pooling: the scope is bound per context instance.
/// </summary>
public abstract class TenantDbContext : ModuleDbContext
{
    public const string TenantFilterName = "TenantScope";

    internal const string UnusableMessage =
        "This tenant context could not be reset after an earlier transaction and is unusable (fail closed); use a new scope.";

    private readonly IWorkspaceScope _workspaceScope;
    private volatile bool _unusable;

    protected TenantDbContext(DbContextOptions options, IWorkspaceScope workspaceScope)
        : base(options)
    {
        _workspaceScope = workspaceScope ?? throw new ArgumentNullException(nameof(workspaceScope));
        // A single-statement SaveChanges would otherwise run without a transaction and be rejected by the
        // command guard; always wrapping keeps every write inside a scoped transaction.
        Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
    }

    /// <summary>
    /// Set by the tenant executor when this context could not be reset after a transaction (P1-D): it may still reference
    /// the ended transaction or the disposed shared connection. The scope interceptor then rejects every command and
    /// transaction of this context, and the executor refuses to enlist it, until the DI scope (and the context) is disposed.
    /// </summary>
    internal bool IsUnusable => _unusable;

    internal void MarkUnusable() => _unusable = true;

    /// <summary>
    /// Read per query by the EF filter (parameterised per context instance). <see cref="Guid.Empty"/>
    /// when there is no scope, which matches no row.
    /// </summary>
    protected Guid CurrentWorkspaceId => _workspaceScope.WorkspaceId ?? Guid.Empty;

    private protected sealed override void FinalizeModel(ModelBuilder modelBuilder)
    {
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

            if (entityType.IsOwned())
            {
                continue; // filtered through its owner
            }

            if (entityType.BaseType is { } baseType)
            {
                if (!typeof(ITenantRow).IsAssignableFrom(baseType.ClrType))
                {
                    throw new InvalidOperationException(
                        $"{clrType.Name} is a tenant row but its root {baseType.ClrType.Name} is not; the tenant filter must be on the hierarchy root.");
                }

                continue; // query filters live on the hierarchy root
            }

            var entity = modelBuilder.Entity(clrType);
            entity.Property(nameof(ITenantRow.WorkspaceId)).HasColumnName(TenantSql.WorkspaceIdColumn).IsRequired();

            var row = Expression.Parameter(clrType, "row");
            var filter = Expression.Lambda(
                Expression.Equal(
                    Expression.Property(row, nameof(ITenantRow.WorkspaceId)),
                    Expression.Property(Expression.Constant(this), nameof(CurrentWorkspaceId))),
                row);
            entity.HasQueryFilter(TenantFilterName, filter);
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
            var name = entry.Metadata.ClrType.Name;

            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.WorkspaceId != scoped)
                {
                    throw new InvalidOperationException(
                        $"{name} must be created in the scoped workspace; cross-workspace writes are not allowed.");
                }

                continue;
            }

            var property = entry.Property(nameof(ITenantRow.WorkspaceId));
            if (entry.State == EntityState.Modified && !Equals(property.OriginalValue, property.CurrentValue))
            {
                throw new InvalidOperationException($"{name}.WorkspaceId is immutable.");
            }

            if (property.OriginalValue is not Guid original || original != scoped)
            {
                throw new InvalidOperationException(
                    $"{name} belongs to another workspace; it cannot be modified or deleted in this scope.");
            }
        }
    }
}
