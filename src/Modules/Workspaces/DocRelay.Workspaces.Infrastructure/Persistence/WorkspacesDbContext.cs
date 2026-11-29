using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>workspace</c> schema. W00 maps the tenant registry <c>workspace.workspaces</c>. Memberships,
/// settings, invitations and the bootstrap flow arrive with W01 and later stories (ADR-015).
/// </summary>
public sealed class WorkspacesDbContext(DbContextOptions<WorkspacesDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = TenantSql.RegistrySchema;

    public const string RegistryTableName = TenantSql.RegistryTable;

    /// <summary>Named EF filter: only the registry row of the scoped workspace (defense in depth over RLS).</summary>
    public const string RegistryFilterName = "RegistryScope";

    /// <summary>Database Design §08 / §09 constraint names (stable, reviewed).</summary>
    public const string StatusCheck = "ck_workspaces_status";
    public const string VersionCheck = "ck_workspaces_version";
    public const string IdNotEmptyCheck = "ck_workspaces_id_not_empty";
    public const string IdUuidV7Check = "ck_workspaces_id_uuidv7";
    public const string SlugUnique = "uq_workspaces_slug";

    public override string Schema => SchemaName;

    public DbSet<WorkspaceRegistryRow> Registry => Set<WorkspaceRegistryRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<WorkspaceRegistryRow>(e =>
        {
            e.ToTable(RegistryTableName, t =>
            {
                t.HasCheckConstraint(StatusCheck, "status IN ('active', 'suspended', 'deletion_pending', 'deleted')");
                t.HasCheckConstraint(VersionCheck, "version > 0");
                t.HasCheckConstraint(IdNotEmptyCheck, "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                // UUIDv7 policy (ADR-013 deferred it to the first entity story). Needs PostgreSQL 17+.
                // uuid_extract_version() is NULL for non-RFC-9562 variants, and a NULL CHECK passes, so
                // COALESCE makes those ids fail.
                t.HasCheckConstraint(IdUuidV7Check, "COALESCE(uuid_extract_version(id), 0) = 7");
            });

            e.HasKey(x => x.Id).HasName("pk_workspaces");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever(); // application-generated UUIDv7
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(160).IsRequired();
            e.Property(x => x.Slug).HasColumnName("slug").HasMaxLength(100).IsRequired();
            e.HasAlternateKey(x => x.Slug).HasName(SlugUnique);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired()
                .HasConversion(v => ToWire(v), v => FromWire(v))
                .HasDefaultValueSql("'active'");
            e.Property(x => x.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired();
            e.Property(x => x.TimeZone).HasColumnName("time_zone").HasMaxLength(80).IsRequired();
            e.Property(x => x.BillingCountry).HasColumnName("billing_country").HasColumnType("char(2)").IsRequired();
            e.Property(x => x.CountryVerifiedAt).HasColumnName("country_verified_at");
            e.Property(x => x.Currency).HasColumnName("currency").HasColumnType("char(3)").IsRequired();
            e.Property(x => x.RegionCode).HasColumnName("region_code").HasMaxLength(30).IsRequired();
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).IsConcurrencyToken();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");

            e.HasQueryFilter(RegistryFilterName, x => x.Id == CurrentWorkspaceId);
        });
    }

    private static string ToWire(WorkspaceRegistryStatus status) => status switch
    {
        WorkspaceRegistryStatus.Active => "active",
        WorkspaceRegistryStatus.Suspended => "suspended",
        WorkspaceRegistryStatus.DeletionPending => "deletion_pending",
        WorkspaceRegistryStatus.Deleted => "deleted",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static WorkspaceRegistryStatus FromWire(string value) => value switch
    {
        "active" => WorkspaceRegistryStatus.Active,
        "suspended" => WorkspaceRegistryStatus.Suspended,
        "deletion_pending" => WorkspaceRegistryStatus.DeletionPending,
        "deleted" => WorkspaceRegistryStatus.Deleted,
        _ => throw new InvalidOperationException("Unknown workspace status in the registry."),
    };
}
