using Microsoft.EntityFrameworkCore;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Base for a module-owned DbContext: one PostgreSQL schema and one migrations history table per
/// module (SAD §06, Database Design §06). No module may use another module's context.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options) : DbContext(options)
{
    /// <summary>The module's PostgreSQL schema (lowercase identifier).</summary>
    public abstract string Schema { get; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);
        base.OnModelCreating(modelBuilder);
    }
}
