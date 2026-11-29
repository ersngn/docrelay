using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging;

/// <summary>Durable module event (Database Design §08 <c>messaging.outbox_messages</c>).</summary>
public sealed class OutboxMessageRow : ITenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string EventType { get; set; } = "";
    public short SchemaVersion { get; set; } = 1;
    public Guid AggregateId { get; set; }
    public long AggregateVersion { get; set; }
    public Guid CorrelationId { get; set; }
    public string Payload { get; set; } = "{}";
    public string Status { get; set; } = "pending";
    public DateTimeOffset AvailableAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Consumer dedup record (<c>messaging.inbox_messages</c>).</summary>
public sealed class InboxMessageRow : ITenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Consumer { get; set; } = "";
    public Guid MessageId { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Tenant job (<c>messaging.jobs</c>, with the ADR-016 §2a <c>attempt_fence</c>).</summary>
public sealed class JobRow : ITenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string JobType { get; set; } = "";
    public Guid ResourceId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public string Status { get; set; } = "queued";
    public string? LastErrorCode { get; set; }
    public int AttemptFence { get; set; }
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>API mutation idempotency (<c>messaging.idempotency_requests</c>); no response body is stored.</summary>
public sealed class IdempotencyRequestRow : ITenantRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public byte[] ActorScopeHash { get; set; } = [];
    public string Operation { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public byte[] RequestHash { get; set; } = [];
    public Guid? ResourceId { get; set; }
    public int? StatusCode { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The technical <c>messaging</c> schema (owned by BuildingBlocks.Infrastructure, ADR-015 §6 / ADR-016). Tenant
/// tables only; <c>messaging.dispatch_queue</c> is deliberately <b>not</b> mapped: the runtime role only inserts
/// pointers (raw SQL through this context, so the tenant interceptor applies) and the scheduler role reaches it
/// through its own data source.
/// </summary>
public sealed class MessagingDbContext(DbContextOptions<MessagingDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "messaging";

    public override string Schema => SchemaName;

    public DbSet<OutboxMessageRow> Outbox => Set<OutboxMessageRow>();

    public DbSet<InboxMessageRow> Inbox => Set<InboxMessageRow>();

    public DbSet<JobRow> Jobs => Set<JobRow>();

    public DbSet<IdempotencyRequestRow> IdempotencyRequests => Set<IdempotencyRequestRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<OutboxMessageRow>(e =>
        {
            e.ToTable("outbox_messages", t => t.HasCheckConstraint("ck_outbox_messages_status", "status IN ('pending', 'processing', 'published', 'dead')"));
            e.HasKey(x => x.Id).HasName("pk_outbox_messages");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_outbox_messages_workspace_id");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(120).IsRequired();
            e.Property(x => x.SchemaVersion).HasColumnName("schema_version").HasDefaultValue((short)1);
            e.Property(x => x.AggregateId).HasColumnName("aggregate_id");
            e.Property(x => x.AggregateVersion).HasColumnName("aggregate_version");
            e.Property(x => x.CorrelationId).HasColumnName("correlation_id");
            e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).HasDefaultValueSql("'pending'");
            e.Property(x => x.AvailableAt).HasColumnName("available_at").HasDefaultValueSql("now()");
            e.Property(x => x.PublishedAt).HasColumnName("published_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.AvailableAt, x.Id }).HasDatabaseName("ix_outbox_messages_workspace_status");
        });

        modelBuilder.Entity<InboxMessageRow>(e =>
        {
            e.ToTable("inbox_messages");
            e.HasKey(x => x.Id).HasName("pk_inbox_messages");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_inbox_messages_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Consumer, x.MessageId }).HasName("uq_inbox_messages_consumer_message");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Consumer).HasColumnName("consumer").HasMaxLength(100).IsRequired();
            e.Property(x => x.MessageId).HasColumnName("message_id");
            e.Property(x => x.ProcessedAt).HasColumnName("processed_at").HasDefaultValueSql("now()");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<JobRow>(e =>
        {
            e.ToTable("jobs", t =>
            {
                t.HasCheckConstraint("ck_jobs_status", "status IN ('queued', 'running', 'succeeded', 'failed', 'dead', 'cancelled')");
                t.HasCheckConstraint("ck_jobs_attempt_fence", "attempt_fence >= 0");
                t.HasCheckConstraint("ck_jobs_version", "version > 0");
            });
            e.HasKey(x => x.Id).HasName("pk_jobs");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_jobs_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.IdempotencyKey }).HasName("uq_jobs_idempotency_key");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.JobType).HasColumnName("job_type").HasMaxLength(100).IsRequired();
            e.Property(x => x.ResourceId).HasColumnName("resource_id");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(180).IsRequired();
            e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).HasDefaultValueSql("'queued'");
            e.Property(x => x.LastErrorCode).HasColumnName("last_error_code").HasMaxLength(80);
            e.Property(x => x.AttemptFence).HasColumnName("attempt_fence").HasDefaultValue(0);
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).IsConcurrencyToken();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.CreatedAt }).HasDatabaseName("ix_jobs_workspace_status");
        });

        modelBuilder.Entity<IdempotencyRequestRow>(e =>
        {
            e.ToTable("idempotency_requests");
            e.HasKey(x => x.Id).HasName("pk_idempotency_requests");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_idempotency_requests_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.ActorScopeHash, x.Operation, x.IdempotencyKey }).HasName("uq_idempotency_requests_key");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.ActorScopeHash).HasColumnName("actor_scope_hash").IsRequired();
            e.Property(x => x.Operation).HasColumnName("operation").HasMaxLength(100).IsRequired();
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(120).IsRequired();
            e.Property(x => x.RequestHash).HasColumnName("request_hash").IsRequired();
            e.Property(x => x.ResourceId).HasColumnName("resource_id");
            e.Property(x => x.StatusCode).HasColumnName("status_code");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasIndex(x => new { x.WorkspaceId, x.ExpiresAt }).HasDatabaseName("ix_idempotency_requests_expiry");
        });
    }
}

/// <summary>Used only by <c>dotnet ef migrations add</c>; never opens a connection.</summary>
internal sealed class MessagingDbContextDesignTimeFactory : IDesignTimeDbContextFactory<MessagingDbContext>
{
    public MessagingDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MessagingDbContext>()
            .UseModuleNpgsql(DesignTimeConnection.Placeholder, MessagingDbContext.SchemaName)
            .Options;
        return new(options, new WorkspaceScope());
    }
}
