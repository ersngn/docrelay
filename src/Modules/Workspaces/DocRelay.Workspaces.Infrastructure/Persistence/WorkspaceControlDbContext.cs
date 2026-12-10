using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>
/// The Workspaces module's control-plane context (ADR-015 §5 table, §10.38): <c>docrelay_control</c> on the role-verified
/// control data source, enlisted in the scope's control-plane transactions (which set <c>app.user_id</c>). It maps only the
/// directory columns of the registry and memberships (read only) and the reservations; no <c>ITenantRow</c>, no migrations
/// (the <c>workspace</c> schema is migrated by <see cref="WorkspacesDbContext"/>). It never sets <c>app.workspace_id</c>.
/// </summary>
public sealed class WorkspaceControlDbContext(DbContextOptions<WorkspaceControlDbContext> options) : ModuleDbContext(options)
{
    public override string Schema => WorkspacesDbContext.SchemaName;

    public DbSet<DirectoryWorkspaceRow> DirectoryWorkspaces => Set<DirectoryWorkspaceRow>();

    public DbSet<DirectoryMembershipRow> DirectoryMemberships => Set<DirectoryMembershipRow>();

    public DbSet<CreationRequestRow> CreationRequests => Set<CreationRequestRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // Only the granted directory columns (id, name, slug, status, locale): any other column would be permission denied.
        modelBuilder.Entity<DirectoryWorkspaceRow>(e =>
        {
            e.ToTable(WorkspacesDbContext.RegistryTableName, t => t.ExcludeFromMigrations());
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.Slug).HasColumnName("slug");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.Locale).HasColumnName("locale");
        });

        // Only the granted membership columns (workspace_id, user_id, role, status).
        modelBuilder.Entity<DirectoryMembershipRow>(e =>
        {
            e.ToTable(WorkspacesDbContext.MembershipsTable, t => t.ExcludeFromMigrations());
            e.HasKey(x => new { x.WorkspaceId, x.UserId });
            e.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Role).HasColumnName("role");
            e.Property(x => x.Status).HasColumnName("status");
        });

        modelBuilder.Entity<CreationRequestRow>(e =>
        {
            CreationRequestMapping.Configure(e);
            e.ToTable(t => t.ExcludeFromMigrations());
        });
    }
}
