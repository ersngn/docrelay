using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>The one mapping of <c>workspace.creation_requests</c>, shared by the migration model and the control-plane context.</summary>
internal static class CreationRequestMapping
{
    public static void Configure(EntityTypeBuilder<CreationRequestRow> e)
    {
        e.ToTable(WorkspacesDbContext.CreationRequestsTable, t =>
        {
            t.HasCheckConstraint("ck_creation_requests_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
            t.HasCheckConstraint("ck_creation_requests_created_workspace_id_uuidv7", "COALESCE(uuid_extract_version(created_workspace_id), 0) = 7");
            t.HasCheckConstraint("ck_creation_requests_idempotency_key", "char_length(idempotency_key) BETWEEN 16 AND 120");
            t.HasCheckConstraint("ck_creation_requests_request_hash", "octet_length(request_hash) = 32");
            t.HasCheckConstraint("ck_creation_requests_status", "status IN ('pending', 'completed', 'failed')");
            t.HasCheckConstraint("ck_creation_requests_completed", "status <> 'completed' OR (status_code = 201 AND completed_at IS NOT NULL)");
            t.HasCheckConstraint("ck_creation_requests_lease", "status <> 'pending' OR (lease_token IS NOT NULL AND lease_until IS NOT NULL)");
        });
        e.HasKey(x => x.Id).HasName("pk_creation_requests");
        e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        e.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
        e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(120).IsRequired();
        e.Property(x => x.RequestHash).HasColumnName("request_hash").IsRequired();
        e.Property(x => x.CreatedWorkspaceId).HasColumnName("created_workspace_id").IsRequired();
        e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired().HasDefaultValueSql("'pending'");
        e.Property(x => x.StatusCode).HasColumnName("status_code");
        e.Property(x => x.LeaseToken).HasColumnName("lease_token");
        e.Property(x => x.LeaseUntil).HasColumnName("lease_until");
        e.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
        e.Property(x => x.CompletedAt).HasColumnName("completed_at");
        e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
        e.Property(x => x.CreatedAt).Metadata.SetBeforeSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
        e.HasAlternateKey(x => new { x.UserId, x.IdempotencyKey }).HasName("uq_creation_requests_user_key");
        e.HasAlternateKey(x => x.CreatedWorkspaceId).HasName("uq_creation_requests_created_workspace_id");
        e.HasIndex(x => new { x.UserId, x.CreatedAt }).HasDatabaseName("ix_creation_requests_user_created_at");
    }
}
