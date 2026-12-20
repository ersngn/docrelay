using DocRelay.Identity.Infrastructure.Abuse;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>identity.request_quotas</c> (ADR-015 Amendment A6): the shared per-client quota windows. A global Identity table
/// like <c>identity.users</c>: no row-level security (no tenant or account data); the boundary is the column grants of
/// the migration script. The count is bounded by the largest supported limit plus one (the store saturates there).
/// </summary>
internal sealed class RequestQuotaWindowConfiguration : IEntityTypeConfiguration<RequestQuotaWindow>
{
    public void Configure(EntityTypeBuilder<RequestQuotaWindow> window)
    {
        window.ToTable("request_quotas", t =>
        {
            t.HasCheckConstraint("ck_request_quotas_operation", "\"operation\" IN ('register', 'verify_email', 'resend_verification', 'sign_in', 'sign_in_account', 'sign_in_account_client', 'mfa_verify', 'step_up_session', 'mfa_confirm_session')");
            t.HasCheckConstraint("ck_request_quotas_partition_hash", "octet_length(\"partition_hash\") = 32");
            t.HasCheckConstraint("ck_request_quotas_permits_used", "\"permits_used\" BETWEEN 1 AND 1000001");
        });
        window.HasKey(w => new { w.Operation, w.PartitionHash }).HasName("pk_request_quotas");
        window.Property(w => w.Operation).HasColumnName("operation").HasMaxLength(32).IsRequired().HasColumnOrder(0);
        window.Property(w => w.PartitionHash).HasColumnName("partition_hash").IsRequired().HasColumnOrder(1);
        window.Property(w => w.WindowEndsAt).HasColumnName("window_ends_at").HasColumnOrder(2);
        window.Property(w => w.PermitsUsed).HasColumnName("permits_used").HasColumnOrder(3);
        window.HasIndex(w => w.WindowEndsAt).HasDatabaseName("ix_request_quotas_window_ends_at");
    }
}
