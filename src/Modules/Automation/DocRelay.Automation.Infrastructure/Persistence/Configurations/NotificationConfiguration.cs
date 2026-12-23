using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Automation.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>automation.notifications</c> (N01 design §4.3). The CHECKs hold what the rules promise for every writer: a final state cannot keep the payload,
/// a sent message has a time and no error, a failed one has a stable reason and never server text.
/// </summary>
internal sealed class NotificationConfiguration : IEntityTypeConfiguration<NotificationRow>
{
    public void Configure(EntityTypeBuilder<NotificationRow> builder)
    {
        builder.ToTable("notifications", t =>
        {
            t.HasCheckConstraint("ck_notifications_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
            t.HasCheckConstraint("ck_notifications_kind", "kind IN ('invitation', 'reminder', 'correction', 'completion', 'team_invite')");
            t.HasCheckConstraint("ck_notifications_locale", "locale IN ('tr', 'en')");
            t.HasCheckConstraint("ck_notifications_status", DeliveryStatusCheck.Sql);
            t.HasCheckConstraint("ck_notifications_payload_erased", "(status IN ('queued', 'sending')) = (protected_payload IS NOT NULL)");
            t.HasCheckConstraint("ck_notifications_payload_expires", "protected_payload IS NULL OR payload_expires_at IS NOT NULL");
            t.HasCheckConstraint("ck_notifications_sent", "status NOT IN ('sent', 'delivered') OR (sent_at IS NOT NULL AND last_error_code IS NULL)");
            t.HasCheckConstraint("ck_notifications_reason", "status NOT IN ('failed', 'bounced') OR last_error_code IS NOT NULL");
            t.HasCheckConstraint("ck_notifications_last_error_code", "last_error_code IS NULL OR (last_error_code COLLATE \"C\") ~ '^[a-z0-9_]{1,80}$'");
        });

        builder.HasKey(x => x.Id).HasName("pk_notifications");
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.CollectionId).HasColumnName("collection_id"); // K01 adds the composite foreign key with the table it names
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(48).IsRequired();
        builder.Property(x => x.DeliveryAddress).HasColumnName("delivery_address").HasMaxLength(256).IsRequired();
        builder.Property(x => x.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired();
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired();
        builder.Property(x => x.DedupKey).HasColumnName("dedup_key").HasMaxLength(180).IsRequired();
        builder.Property(x => x.ProtectedPayload).HasColumnName("protected_payload");
        builder.Property(x => x.PayloadExpiresAt).HasColumnName("payload_expires_at");
        builder.Property(x => x.LastErrorCode).HasColumnName("last_error_code").HasMaxLength(80);
        builder.Property(x => x.SentAt).HasColumnName("sent_at");
        builder.Property(x => x.SentAt).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore); // no INSERT grant
        // Written by the database only (no INSERT grant on the column).
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").ValueGeneratedOnAdd();

        builder.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_automation_notifications_workspace_id");
        builder.HasAlternateKey(x => new { x.WorkspaceId, x.DedupKey }).HasName("uq_automation_notifications_dedup_key");
        builder.HasIndex(x => new { x.WorkspaceId, x.Status, x.CreatedAt }).HasDatabaseName("ix_automation_notifications_1");
    }
}
