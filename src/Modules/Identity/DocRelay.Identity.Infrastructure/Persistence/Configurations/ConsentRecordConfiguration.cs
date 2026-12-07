using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Consent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>identity.consent_records</c> (ADR-015 Amendment A5): the table, its checks and its foreign key. A global Identity
/// table like <c>identity.users</c>: no row-level security; the boundary is the INSERT-only column grant of the migration
/// script. <c>recorded_at</c> is not granted, so it is never part of an INSERT and always the database clock.
/// </summary>
internal sealed class ConsentRecordConfiguration : IEntityTypeConfiguration<ConsentRecord>
{
    public void Configure(EntityTypeBuilder<ConsentRecord> record)
    {
        record.ToTable("consent_records", t =>
        {
            t.HasCheckConstraint("ck_consent_records_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_consent_records_document", "\"document\" IN ('terms', 'marketing')");
            t.HasCheckConstraint("ck_consent_records_decision",
                "(\"document\" = 'terms' AND \"decision\" = 'accepted') OR (\"document\" = 'marketing' AND \"decision\" IN ('granted', 'withdrawn'))");
            t.HasCheckConstraint("ck_consent_records_version", "\"version\" ~ '^[A-Za-z0-9._-]{1,40}$'");
            t.HasCheckConstraint("ck_consent_records_locale", "\"locale\" IN ('tr', 'en')");
        });
        record.HasKey(r => r.Id).HasName("pk_consent_records");
        record.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        record.Property(r => r.UserId).HasColumnName("user_id").HasColumnOrder(1);
        record.Property(r => r.Document).HasColumnName("document").HasMaxLength(48).IsRequired().HasColumnOrder(2);
        record.Property(r => r.Version).HasColumnName("version").HasMaxLength(ConsentRules.VersionMaxLength).IsRequired().HasColumnOrder(3);
        record.Property(r => r.Decision).HasColumnName("decision").HasMaxLength(48).IsRequired().HasColumnOrder(4);
        record.Property(r => r.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired().HasColumnOrder(5);
        record.Property(r => r.RecordedAt).HasColumnName("recorded_at").HasDefaultValueSql("clock_timestamp()").NotWrittenByTracking().HasColumnOrder(6);

        record.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId)
            .HasConstraintName("fk_consent_records_users").OnDelete(DeleteBehavior.Restrict);
    }
}
