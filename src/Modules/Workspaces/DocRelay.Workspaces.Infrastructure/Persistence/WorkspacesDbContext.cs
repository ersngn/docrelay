using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>workspace</c> schema and its migrations: the tenant registry <c>workspace.workspaces</c> (W00), the
/// memberships and settings (W01, tenant rows; W02 updates, ADR-023) and, for the migration only, the control-plane reservation table
/// <c>workspace.creation_requests</c> (W01; the runtime role has no privilege on it, the control plane uses
/// <see cref="WorkspaceControlDbContext"/>). Invitations and later tables arrive with their stories (ADR-015).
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

    public const string MembershipsTable = "memberships";
    public const string SettingsTable = "settings";
    public const string CreationRequestsTable = "creation_requests";

    public DbSet<WorkspaceRegistryRow> Registry => Set<WorkspaceRegistryRow>();

    public DbSet<MembershipRow> Memberships => Set<MembershipRow>();

    public DbSet<SettingsRow> Settings => Set<SettingsRow>();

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

            // ADR-015 A9 R6: the runtime role may INSERT only the creation columns. EF never sends the columns that take their
            // database defaults or belong to later stories (version, timestamps, the billing-country verification of W02).
            e.Property(x => x.Version).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.UpdatedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.CreatedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.CountryVerifiedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);

            // ADR-023 (W02, OD-W02-7): the runtime role may UPDATE only name, locale, time_zone, version and updated_at. A tracked
            // change to any other column fails closed (standards §7, NotWrittenByTracking); the billing columns stay with billing.
            NotUpdated(e.Property(x => x.Slug));
            NotUpdated(e.Property(x => x.Status));
            NotUpdated(e.Property(x => x.BillingCountry));
            NotUpdated(e.Property(x => x.CountryVerifiedAt));
            NotUpdated(e.Property(x => x.Currency));
            NotUpdated(e.Property(x => x.RegionCode));
            NotUpdated(e.Property(x => x.CreatedAt));
        });

        modelBuilder.Entity<MembershipRow>(e =>
        {
            e.ToTable(MembershipsTable, t =>
            {
                t.HasCheckConstraint("ck_memberships_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                t.HasCheckConstraint("ck_memberships_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                t.HasCheckConstraint("ck_memberships_role", "role IN ('owner', 'admin', 'member', 'viewer')");
                t.HasCheckConstraint("ck_memberships_status", "status IN ('active', 'suspended', 'removed')");
                t.HasCheckConstraint("ck_memberships_version", "version > 0");
            });
            e.HasKey(x => x.Id).HasName("pk_memberships");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
            e.Property(x => x.Role).HasColumnName("role").HasMaxLength(48).IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired().HasDefaultValueSql("'active'");
            e.Property(x => x.CanDownload).HasColumnName("can_download").HasDefaultValue(false);
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).IsConcurrencyToken();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.Version).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.UpdatedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.CreatedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_memberships_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.UserId }).HasName("uq_memberships_workspace_user");
            e.HasIndex(x => new { x.WorkspaceId, x.Role, x.Status }).HasDatabaseName("ix_memberships_workspace_role_status");
            e.HasIndex(x => new { x.UserId, x.Status }).HasDatabaseName("ix_memberships_user_status");
        });

        modelBuilder.Entity<SettingsRow>(e =>
        {
            e.ToTable(SettingsTable, t =>
            {
                t.HasCheckConstraint("ck_settings_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                t.HasCheckConstraint("ck_settings_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                t.HasCheckConstraint("ck_settings_default_access_policy", "default_access_policy IN ('link_only', 'email_otp')");
                // Owner decision D-3: NULL = not configured (PRD/SAD D-03 open); a configured value is positive.
                t.HasCheckConstraint("ck_settings_retention_days", "retention_days IS NULL OR retention_days > 0");
                t.HasCheckConstraint("ck_settings_link_ttl_hours", "link_ttl_hours IS NULL OR link_ttl_hours > 0");
                t.HasCheckConstraint("ck_settings_version", "version > 0");
                // ADR-023 (OD-W02-2): a configured default reminder policy is a real UUIDv7 (only null is accepted until N02).
                t.HasCheckConstraint(
                    "ck_settings_default_reminder_policy_id",
                    "default_reminder_policy_id IS NULL OR (default_reminder_policy_id <> '00000000-0000-0000-0000-000000000000'::uuid AND COALESCE(uuid_extract_version(default_reminder_policy_id), 0) = 7)");
            });
            e.HasKey(x => x.Id).HasName("pk_settings");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.DefaultAccessPolicy).HasColumnName("default_access_policy").HasMaxLength(48).IsRequired().HasDefaultValueSql("'link_only'");
            e.Property(x => x.OwnerMfaRequired).HasColumnName("owner_mfa_required").HasDefaultValue(false);
            e.Property(x => x.RetentionDays).HasColumnName("retention_days");
            e.Property(x => x.LinkTtlHours).HasColumnName("link_ttl_hours");
            e.Property(x => x.DefaultReminderPolicyId).HasColumnName("default_reminder_policy_id");
            e.Property(x => x.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired();
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).IsConcurrencyToken();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.Version).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.UpdatedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(x => x.CreatedAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            // W01's insert is unchanged: the new column takes its database default (NULL).
            e.Property(x => x.DefaultReminderPolicyId).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);

            // ADR-023 (W02): the runtime role may UPDATE only default_access_policy, default_reminder_policy_id, version and
            // updated_at; a tracked change to any other column fails closed (standards §7).
            NotUpdated(e.Property(x => x.WorkspaceId));
            NotUpdated(e.Property(x => x.OwnerMfaRequired));
            NotUpdated(e.Property(x => x.RetentionDays));
            NotUpdated(e.Property(x => x.LinkTtlHours));
            NotUpdated(e.Property(x => x.Locale));
            NotUpdated(e.Property(x => x.CreatedAt));
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_settings_workspace_id");
            e.HasAlternateKey(x => x.WorkspaceId).HasName("uq_settings_workspace");
        });

        // Mapped here only so this context's migrations own the table; never queried through this context.
        modelBuilder.Entity<CreationRequestRow>(CreationRequestMapping.Configure);
    }

    /// <summary>Insert-only column (ADR-023): a tracked update of it throws instead of being sent or silently dropped.</summary>
    private static void NotUpdated<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<T> property) =>
        property.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);

    /// <summary>The wire value of a registry status (Database Design §09).</summary>
    public static string StatusWire(WorkspaceRegistryStatus status) => ToWire(status);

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
