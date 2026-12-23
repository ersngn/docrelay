using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Automation.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>automation.delivery_attempts</c> (N01 design §4.3). <see cref="PossibleAcceptanceUnique"/> is the database's backstop of INV-1: while an attempt
/// is open, accepted or uncertain, no second one can exist for the notification. The code CHECK closes its gap: a failed row without a code would
/// otherwise escape the index.
/// </summary>
internal sealed class DeliveryAttemptConfiguration : IEntityTypeConfiguration<DeliveryAttemptRow>
{
    public const string PossibleAcceptanceUnique = "uq_delivery_attempts_possible_acceptance";

    public void Configure(EntityTypeBuilder<DeliveryAttemptRow> builder)
    {
        builder.ToTable("delivery_attempts", t =>
        {
            t.HasCheckConstraint("ck_delivery_attempts_id_uuidv7", "COALESCE(uuid_extract_version(id), 0) = 7");
            t.HasCheckConstraint("ck_delivery_attempts_attempt_no", "attempt_no BETWEEN 1 AND 20");
            t.HasCheckConstraint("ck_delivery_attempts_status", DeliveryStatusCheck.Sql);
            t.HasCheckConstraint("ck_delivery_attempts_open", "(status = 'sending') = (finished_at IS NULL)");
            t.HasCheckConstraint("ck_delivery_attempts_failed_code", "status <> 'failed' OR error_code IS NOT NULL");
            t.HasCheckConstraint("ck_delivery_attempts_error_code", "error_code IS NULL OR (error_code COLLATE \"C\") ~ '^[a-z0-9_]{1,80}$'");
        });

        builder.HasKey(x => x.Id).HasName("pk_delivery_attempts");
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.NotificationId).HasColumnName("notification_id").IsRequired();
        builder.Property(x => x.AttemptNo).HasColumnName("attempt_no").IsRequired();
        builder.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(40).IsRequired();
        builder.Property(x => x.ProviderMessageId).HasColumnName("provider_message_id").HasMaxLength(180);
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired();
        builder.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(80);
        builder.Property(x => x.FinishedAt).HasColumnName("finished_at");
        // Written by the database only (no INSERT grant on the column).
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").ValueGeneratedOnAdd();

        builder.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_automation_delivery_attempts_workspace_id");
        builder.HasAlternateKey(x => new { x.WorkspaceId, x.NotificationId, x.AttemptNo }).HasName("uq_automation_delivery_attempts_attempt");
        builder.HasIndex(x => new { x.WorkspaceId, x.NotificationId }).HasDatabaseName(PossibleAcceptanceUnique).IsUnique()
            .HasFilter("status <> 'failed' OR error_code = 'outcome_unknown'");
    }
}
