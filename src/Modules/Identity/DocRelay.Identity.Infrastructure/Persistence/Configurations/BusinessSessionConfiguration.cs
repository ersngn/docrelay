using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>identity.sessions</c> (I02, ADR-015 A8.1): durable business sessions. A global Identity table like
/// <c>identity.users</c> — no row-level security (the lookup by handle precedes knowing the user); the boundary is the
/// column grants of the migration script (<c>docrelay_control</c> only; no DELETE). <c>created_at</c> and
/// <c>revoked_at</c> are never part of an INSERT (<c>created_at</c> is always the database clock, <c>revoked_at</c> starts
/// NULL and only an <c>ExecuteUpdate</c> sets it); the other times are written from the database clock by the store.
/// </summary>
internal sealed class BusinessSessionConfiguration : IEntityTypeConfiguration<BusinessSession>
{
    public void Configure(EntityTypeBuilder<BusinessSession> session)
    {
        session.ToTable("sessions", t =>
        {
            t.HasCheckConstraint("ck_sessions_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_sessions_audience", "\"audience\" = 'business'");
            t.HasCheckConstraint("ck_sessions_secret_hash", "octet_length(\"secret_hash\") = 32");
            t.HasCheckConstraint("ck_sessions_security_stamp_hash", "octet_length(\"security_stamp_hash\") = 32");
            t.HasCheckConstraint("ck_sessions_times", "\"last_seen_at\" <= \"expires_at\" AND \"created_at\" < \"expires_at\"");
        });
        session.HasKey(s => s.Id).HasName("pk_sessions");
        session.Property(s => s.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        session.Property(s => s.UserId).HasColumnName("user_id").HasColumnOrder(1);
        session.Property(s => s.Audience).HasColumnName("audience").HasMaxLength(16).IsRequired().HasColumnOrder(2);
        session.Property(s => s.SecretHash).HasColumnName("secret_hash").IsRequired().HasColumnOrder(3);
        session.Property(s => s.SecurityStampHash).HasColumnName("security_stamp_hash").IsRequired().HasColumnOrder(4);
        session.Property(s => s.Persistent).HasColumnName("persistent").HasColumnOrder(5);
        session.Property(s => s.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").NotWrittenByTracking().HasColumnOrder(6);
        session.Property(s => s.LastSeenAt).HasColumnName("last_seen_at").HasColumnOrder(7);
        session.Property(s => s.ExpiresAt).HasColumnName("expires_at").HasColumnOrder(8);
        session.Property(s => s.RevokedAt).HasColumnName("revoked_at").NotWrittenByTracking().HasColumnOrder(9);

        session.HasIndex(s => s.SecretHash).IsUnique().HasDatabaseName("ux_sessions_secret_hash");
        session.HasIndex(s => new { s.UserId, s.ExpiresAt }).HasDatabaseName("ix_sessions_user_id_expires_at");
        session.HasOne<DocRelayUser>().WithMany().HasForeignKey(s => s.UserId)
            .HasConstraintName("fk_sessions_users").OnDelete(DeleteBehavior.Restrict);
    }
}
