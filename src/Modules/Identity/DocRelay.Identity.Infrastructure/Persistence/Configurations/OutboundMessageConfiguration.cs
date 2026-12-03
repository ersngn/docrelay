using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Outbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>identity.outbound_messages</c> (ADR-015 §8): the complete table, its constraints, foreign key and partial
/// indexes. RLS, the four policies and the column grants are reviewed migration SQL. The producer's INSERT lists exactly
/// the columns <c>docrelay_control</c> may insert, always explicitly (status, attempt count and availability included,
/// so nothing is generated or read back); the delivery columns belong to the relay (I01-T04) and are never written here.
/// </summary>
internal sealed class OutboundMessageConfiguration : IEntityTypeConfiguration<OutboundMessage>
{
    public void Configure(EntityTypeBuilder<OutboundMessage> message)
    {
        message.ToTable("outbound_messages", t =>
        {
            t.HasCheckConstraint("ck_outbound_messages_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_outbound_messages_kind", "\"kind\" IN ('email_verification', 'password_reset', 'email_change')");
            t.HasCheckConstraint("ck_outbound_messages_status", "\"status\" IN ('queued', 'sending', 'sent', 'dead')");
            t.HasCheckConstraint("ck_outbound_messages_attempts",
                "\"attempt_count\" >= 0 AND \"max_attempts\" > 0 AND \"attempt_count\" <= \"max_attempts\"");
            t.HasCheckConstraint("ck_outbound_messages_sending_lease",
                "\"status\" <> 'sending' OR (\"lease_token\" IS NOT NULL AND \"lease_until\" IS NOT NULL)");
            t.HasCheckConstraint("ck_outbound_messages_queued_attempt_left", "\"status\" <> 'queued' OR \"attempt_count\" < \"max_attempts\"");
        });
        message.HasKey(m => m.Id).HasName("pk_outbound_messages");
        message.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        message.Property(m => m.UserId).HasColumnName("user_id").HasColumnOrder(1);
        message.Property(m => m.Kind).HasColumnName("kind").HasMaxLength(48).IsRequired().HasColumnOrder(2);
        message.Property(m => m.RecipientEmail).HasColumnName("recipient_email").HasMaxLength(256).IsRequired().HasColumnOrder(3);
        message.Property(m => m.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired().HasColumnOrder(4);
        message.Property(m => m.Payload).HasColumnName("payload").IsRequired().HasColumnOrder(5);
        message.Property(m => m.KeyVersion).HasColumnName("key_version").HasColumnOrder(6);
        message.Property(m => m.Status).HasColumnName("status").HasMaxLength(48).IsRequired()
            .HasDefaultValue(OutboundMessageStatuses.Queued).AlwaysInserted().HasColumnOrder(7);
        message.Property(m => m.AttemptCount).HasColumnName("attempt_count").HasDefaultValue(0).AlwaysInserted().HasColumnOrder(8);
        message.Property(m => m.MaxAttempts).HasColumnName("max_attempts").HasColumnOrder(9);
        message.Property(m => m.AvailableAt).HasColumnName("available_at").HasDefaultValueSql("now()").AlwaysInserted().HasColumnOrder(10);
        message.Property(m => m.LeaseUntil).HasColumnName("lease_until").NotWrittenByTracking().HasColumnOrder(11);
        message.Property(m => m.LeaseToken).HasColumnName("lease_token").NotWrittenByTracking().HasColumnOrder(12);
        message.Property(m => m.LastErrorCode).HasColumnName("last_error_code").HasMaxLength(64).NotWrittenByTracking().HasColumnOrder(13);
        message.Property(m => m.SentAt).HasColumnName("sent_at").NotWrittenByTracking().HasColumnOrder(14);
        message.Property(m => m.ExpiresAt).HasColumnName("expires_at").HasColumnOrder(15);
        message.Property(m => m.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").NotWrittenByTracking().HasColumnOrder(16);

        message.HasOne<DocRelayUser>().WithMany().HasForeignKey(m => m.UserId)
            .HasConstraintName("fk_outbound_messages_users").OnDelete(DeleteBehavior.Restrict);
        message.HasIndex(m => new { m.AvailableAt, m.Id }).HasDatabaseName("ix_outbound_messages_queued").HasFilter("\"status\" = 'queued'");
        message.HasIndex(m => new { m.LeaseUntil, m.Id }).HasDatabaseName("ix_outbound_messages_sending").HasFilter("\"status\" = 'sending'");
    }
}
