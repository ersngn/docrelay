using DocRelay.Identity.Infrastructure.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>identity.users</c> (Database Design §08; ADR-015 Amendment A2). Change tracking inserts only the pending-account
/// columns the control role may insert; confirmation, password, display name, phone number, lockout end and creation
/// time are never written by tracking (the initial activation is an explicit <c>ExecuteUpdate</c>).
/// <c>ck_users_activation_state</c> is the pending/confirmed invariant; the guard trigger is reviewed migration SQL.
/// </summary>
internal sealed class DocRelayUserConfiguration : IEntityTypeConfiguration<DocRelayUser>
{
    public void Configure(EntityTypeBuilder<DocRelayUser> user)
    {
        user.ToTable("users", t => t.HasCheckConstraint("ck_users_activation_state",
            "(\"email_confirmed\" AND \"password_hash\" IS NOT NULL AND \"password_hash\" <> '' " +
            "AND \"display_name\" IS NOT NULL AND btrim(\"display_name\") <> '') " +
            "OR (NOT \"email_confirmed\" AND \"password_hash\" IS NULL AND \"display_name\" IS NULL)"));
        user.HasKey(u => u.Id).HasName("pk_users");
        user.Property(u => u.Id).HasColumnName("id").ValueGeneratedNever();
        user.Property(u => u.UserName).HasColumnName("user_name").HasMaxLength(256).IsRequired();
        user.Property(u => u.NormalizedUserName).HasColumnName("normalized_user_name").HasMaxLength(256).IsRequired();
        user.Property(u => u.Email).HasColumnName("email").HasMaxLength(256).IsRequired();
        user.Property(u => u.NormalizedEmail).HasColumnName("normalized_email").HasMaxLength(256).IsRequired();
        user.Property(u => u.EmailConfirmed).HasColumnName("email_confirmed").HasDefaultValue(false).NotWrittenByTracking();
        user.Property(u => u.PasswordHash).HasColumnName("password_hash").NotWrittenByTracking();
        user.Property(u => u.SecurityStamp).HasColumnName("security_stamp");
        user.Property(u => u.ConcurrencyStamp).HasColumnName("concurrency_stamp").IsConcurrencyToken();
        user.Property(u => u.PhoneNumber).HasColumnName("phone_number").NotWrittenByTracking();
        user.Property(u => u.PhoneNumberConfirmed).HasColumnName("phone_number_confirmed");
        user.Property(u => u.TwoFactorEnabled).HasColumnName("two_factor_enabled");
        user.Property(u => u.LockoutEnd).HasColumnName("lockout_end").NotWrittenByTracking();
        user.Property(u => u.LockoutEnabled).HasColumnName("lockout_enabled");
        user.Property(u => u.AccessFailedCount).HasColumnName("access_failed_count");
        // Pending accounts have no profile yet (Amendment A2: activation sets it). The API limit is narrower (120).
        user.Property(u => u.DisplayName).HasColumnName("display_name").HasMaxLength(160).NotWrittenByTracking();
        user.Property(u => u.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired();
        user.Property(u => u.TimeZone).HasColumnName("time_zone").HasMaxLength(80).IsRequired();
        user.Property(u => u.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()").NotWrittenByTracking();
        user.HasIndex(u => u.NormalizedUserName).IsUnique().HasDatabaseName("ux_users_normalized_user_name");
        user.HasIndex(u => u.NormalizedEmail).IsUnique().HasDatabaseName("ux_users_normalized_email");
    }
}
