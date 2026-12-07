using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.IntegrationTests.Database;

/// <summary>
/// Test-only schema that exercises the conventions future module migrations must use: a workspace
/// registry (policy on id), a tenant parent and a child with a composite tenant foreign key
/// (workspace_id, parent_id) → parents(workspace_id, id). Created by the migrator role, like real DDL.
/// It is not a product table and never exists outside test databases.
/// </summary>
internal static class ProbeSchema
{
    public const string Schema = "tenancy_probe";

    public static async Task CreateAsync(string migratorConnectionString)
    {
        // Test-owned DDL (P1-B): written out here, never rendered by a production SQL helper, so a change of a helper
        // cannot silently change the schema the tenant tests run against.
        const string sql = """
            CREATE SCHEMA IF NOT EXISTS tenancy_probe;
            REVOKE ALL ON SCHEMA tenancy_probe FROM PUBLIC;
            GRANT USAGE ON SCHEMA tenancy_probe TO docrelay_app;
            CREATE TABLE tenancy_probe.workspaces (
              id uuid NOT NULL PRIMARY KEY CHECK (id <> '00000000-0000-0000-0000-000000000000'),
              name text NOT NULL);
            CREATE TABLE tenancy_probe.parents (
              id uuid NOT NULL PRIMARY KEY,
              workspace_id uuid NOT NULL REFERENCES tenancy_probe.workspaces (id),
              name text NOT NULL,
              UNIQUE (workspace_id, id));
            CREATE TABLE tenancy_probe.children (
              id uuid NOT NULL PRIMARY KEY,
              workspace_id uuid NOT NULL REFERENCES tenancy_probe.workspaces (id),
              parent_id uuid NOT NULL,
              label text NOT NULL,
              UNIQUE (workspace_id, id),
              FOREIGN KEY (workspace_id, parent_id) REFERENCES tenancy_probe.parents (workspace_id, id));
            ALTER TABLE tenancy_probe.workspaces ENABLE ROW LEVEL SECURITY;
            ALTER TABLE tenancy_probe.workspaces FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_scope ON tenancy_probe.workspaces
              USING (id = NULLIF(current_setting('app.workspace_id', true), '')::uuid)
              WITH CHECK (id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
            GRANT SELECT, INSERT ON TABLE tenancy_probe.workspaces TO docrelay_app;
            ALTER TABLE tenancy_probe.parents ENABLE ROW LEVEL SECURITY;
            ALTER TABLE tenancy_probe.parents FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_scope ON tenancy_probe.parents
              USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid)
              WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
            GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE tenancy_probe.parents TO docrelay_app;
            ALTER TABLE tenancy_probe.children ENABLE ROW LEVEL SECURITY;
            ALTER TABLE tenancy_probe.children FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_scope ON tenancy_probe.children
              USING (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid)
              WITH CHECK (workspace_id = NULLIF(current_setting('app.workspace_id', true), '')::uuid);
            GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE tenancy_probe.children TO docrelay_app;
            """;

        await using var connection = new NpgsqlConnection(migratorConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

internal sealed class ProbeWorkspace
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";
}

internal sealed class ProbeParent : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public string Name { get; set; } = "";
}

internal sealed class ProbeChild : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid ParentId { get; set; }

    public string Label { get; set; } = "";
}

internal sealed class ProbeDbContext(DbContextOptions<ProbeDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = ProbeSchema.Schema;

    public const string HiddenFilterName = "HideHidden";

    public const string HiddenLabel = "hidden";

    public override string Schema => SchemaName;

    public DbSet<ProbeWorkspace> Workspaces => Set<ProbeWorkspace>();

    public DbSet<ProbeParent> Parents => Set<ProbeParent>();

    public DbSet<ProbeChild> Children => Set<ProbeChild>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProbeWorkspace>(e =>
        {
            e.ToTable("workspaces");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name");
        });
        modelBuilder.Entity<ProbeParent>(e =>
        {
            e.ToTable("parents");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id });
            e.HasOne<ProbeWorkspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });
        modelBuilder.Entity<ProbeChild>(e =>
        {
            e.ToTable("children");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ParentId).HasColumnName("parent_id");
            e.Property(x => x.Label).HasColumnName("label");
            e.HasOne<ProbeWorkspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
            e.HasOne<ProbeParent>().WithMany()
                .HasForeignKey(x => new { x.WorkspaceId, x.ParentId })
                .HasPrincipalKey(x => new { x.WorkspaceId, x.Id });
        });

        // A module-owned named filter must coexist with the base TenantScope filter.
        modelBuilder.Entity<ProbeChild>().HasQueryFilter(HiddenFilterName, c => c.Label != HiddenLabel);

        // Tenant filter, workspace_id mapping and model validation are applied by the base class afterwards.
    }
}
