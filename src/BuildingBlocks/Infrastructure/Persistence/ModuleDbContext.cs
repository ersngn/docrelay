using Microsoft.EntityFrameworkCore;

namespace DocRelay.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Base for a module-owned DbContext: one PostgreSQL schema and one migrations history table per
/// module (SAD §06, Database Design §06). No module may use another module's context.
/// Model building is sealed: modules configure entities in <see cref="ConfigureModel"/>, and base rules
/// (for tenant contexts, the tenant filter and validation) always run afterwards, whatever the module does.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options) : DbContext(options)
{
    /// <summary>The module's PostgreSQL schema (lowercase identifier).</summary>
    public abstract string Schema { get; }

    protected sealed override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);
        ConfigureModel(modelBuilder);
        FinalizeModel(modelBuilder);
    }

    /// <summary>
    /// Module entity configuration. Any additional query filter must be <b>named</b>
    /// (<c>HasQueryFilter("Name", …)</c>) so it coexists with the tenant filter.
    /// </summary>
    protected virtual void ConfigureModel(ModelBuilder modelBuilder)
    {
    }

    private protected virtual void FinalizeModel(ModelBuilder modelBuilder)
    {
    }
}
