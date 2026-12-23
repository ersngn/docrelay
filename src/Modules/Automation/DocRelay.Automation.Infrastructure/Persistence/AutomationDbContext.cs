using DocRelay.Automation.Infrastructure.Persistence.Configurations;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Automation.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>automation</c> schema: <c>notifications</c> and <c>delivery_attempts</c> (N01 design §4.3). Security (canonical RLS, column grants, the
/// registry and composite foreign keys) is reviewed SQL in the frozen scripts of the <c>Notifications</c> migration. The reminder tables arrive with
/// N02.
/// </summary>
public sealed class AutomationDbContext(DbContextOptions<AutomationDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "automation";

    public override string Schema => SchemaName;

    public DbSet<NotificationRow> Notifications => Set<NotificationRow>();

    public DbSet<DeliveryAttemptRow> DeliveryAttempts => Set<DeliveryAttemptRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfiguration(new NotificationConfiguration());
        modelBuilder.ApplyConfiguration(new DeliveryAttemptConfiguration());
    }
}
