using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Audit.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>audit</c> schema: <c>audit.audit_events</c> (U01 design §5.1). Security (canonical RLS, the append-only runtime
/// grants, the guard triggers, the registry foreign key) is reviewed SQL in the frozen scripts of the <c>AuditEvents</c> migration.
/// Rows are appended only by <c>AuditEventStore</c> (one reviewed statement) and read only by <c>ActivityQuery</c>.
/// </summary>
public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "audit";
    public const string EventsTable = "audit_events";

    public override string Schema => SchemaName;

    public DbSet<AuditEventRow> Events => Set<AuditEventRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<AuditEventRow>(e =>
        {
            e.ToTable(EventsTable, t =>
            {
                t.HasCheckConstraint("ck_audit_events_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
                t.HasCheckConstraint("ck_audit_events_actor_type", "actor_type IN ('user', 'recipient', 'system', 'platform_admin')");
                t.HasCheckConstraint("ck_audit_events_action_code", "(action_code COLLATE \"C\") ~ '^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)+$'");
                t.HasCheckConstraint("ck_audit_events_resource_type", "(resource_type COLLATE \"C\") ~ '^[a-z][a-z0-9_-]*$'");
                t.HasCheckConstraint("ck_audit_events_outcome", "outcome IN ('success', 'denied', 'failure')");
                t.HasCheckConstraint("ck_audit_events_reason_code", "reason_code IS NULL OR (outcome <> 'success' AND (reason_code COLLATE \"C\") ~ '^[a-z][a-z0-9_.]*$')");
            });

            e.HasKey(x => x.Id).HasName("pk_audit_events");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.SourceEventId).HasColumnName("source_event_id");
            e.Property(x => x.ActorType).HasColumnName("actor_type").HasMaxLength(48).IsRequired();
            e.Property(x => x.ActorId).HasColumnName("actor_id");
            e.Property(x => x.ActionCode).HasColumnName("action_code").HasMaxLength(100).IsRequired();
            e.Property(x => x.ResourceType).HasColumnName("resource_type").HasMaxLength(80).IsRequired();
            e.Property(x => x.ResourceId).HasColumnName("resource_id");
            e.Property(x => x.Outcome).HasColumnName("outcome").HasMaxLength(30).IsRequired();
            e.Property(x => x.ReasonCode).HasColumnName("reason_code").HasMaxLength(100);
            e.Property(x => x.CorrelationId).HasColumnName("correlation_id");
            e.Property(x => x.OccurredAt).HasColumnName("occurred_at");
            // Written by the database only (DEFAULT clock_timestamp(); no runtime INSERT grant on the column; AP-2).
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").ValueGeneratedOnAdd();

            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_audit_audit_events_workspace_id");
            e.HasIndex(x => new { x.WorkspaceId, x.SourceEventId }).HasDatabaseName("uq_audit_audit_events_source_event").IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.OccurredAt, x.Id }).HasDatabaseName("ix_audit_audit_events_1")
                .IsDescending(false, true, true);
            e.HasIndex(x => new { x.WorkspaceId, x.ResourceId, x.OccurredAt, x.Id }).HasDatabaseName("ix_audit_audit_events_2")
                .IsDescending(false, false, true, true);
        });
    }
}

/// <summary>Persistence row of <c>audit.audit_events</c> (U01 design §5.1; revises Database Design: no <c>metadata</c>).</summary>
public sealed class AuditEventRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid SourceEventId { get; set; }

    public string ActorType { get; set; } = "";

    public Guid? ActorId { get; set; }

    public string ActionCode { get; set; } = "";

    public string ResourceType { get; set; } = "";

    public Guid? ResourceId { get; set; }

    public string Outcome { get; set; } = "";

    public string? ReasonCode { get; set; }

    public Guid CorrelationId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
