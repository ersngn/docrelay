using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>identity</c> schema. Identity is global control-plane data with its own access policy (ADR-015 §2 and
/// its I01-T01 amendment): it is not tenant-filtered and has no tenant RLS. At runtime it runs only on the
/// <c>docrelay_control</c> data source, enlisted in the control-plane unit of work, and reads only granted columns
/// (never <c>password_hash</c>). <c>identity.outbound_messages</c> is created by reviewed SQL (<see cref="IdentitySql"/>)
/// and written by an explicit parameterized INSERT, so it is not mapped here.
/// </summary>
public sealed class IdentityModuleDbContext(DbContextOptions<IdentityModuleDbContext> options) : ModuleDbContext(options)
{
    public const string SchemaName = "identity";

    public override string Schema => SchemaName;

    internal DbSet<DocRelayUser> Users => Set<DocRelayUser>();

    internal DbSet<IdentityUserToken<Guid>> UserTokens => Set<IdentityUserToken<Guid>>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<DocRelayUser>(user =>
        {
            user.ToTable("users");
            user.HasKey(u => u.Id).HasName("pk_users");
            user.Property(u => u.Id).HasColumnName("id").ValueGeneratedNever();
            user.Property(u => u.UserName).HasColumnName("user_name").HasMaxLength(256).IsRequired();
            user.Property(u => u.NormalizedUserName).HasColumnName("normalized_user_name").HasMaxLength(256).IsRequired();
            user.Property(u => u.Email).HasColumnName("email").HasMaxLength(256).IsRequired();
            user.Property(u => u.NormalizedEmail).HasColumnName("normalized_email").HasMaxLength(256).IsRequired();
            user.Property(u => u.EmailConfirmed).HasColumnName("email_confirmed");
            user.Property(u => u.PasswordHash).HasColumnName("password_hash");
            user.Property(u => u.SecurityStamp).HasColumnName("security_stamp");
            user.Property(u => u.ConcurrencyStamp).HasColumnName("concurrency_stamp").IsConcurrencyToken();
            user.Property(u => u.PhoneNumber).HasColumnName("phone_number");
            user.Property(u => u.PhoneNumberConfirmed).HasColumnName("phone_number_confirmed");
            user.Property(u => u.TwoFactorEnabled).HasColumnName("two_factor_enabled");
            user.Property(u => u.LockoutEnd).HasColumnName("lockout_end");
            user.Property(u => u.LockoutEnabled).HasColumnName("lockout_enabled");
            user.Property(u => u.AccessFailedCount).HasColumnName("access_failed_count");
            // Pending accounts have no profile yet (Amendment A2: email-first activation sets it).
            user.Property(u => u.DisplayName).HasColumnName("display_name").HasMaxLength(160);
            user.Property(u => u.Locale).HasColumnName("locale").HasMaxLength(10).IsRequired();
            user.Property(u => u.TimeZone).HasColumnName("time_zone").HasMaxLength(80).IsRequired();
            user.Property(u => u.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            user.HasIndex(u => u.NormalizedUserName).IsUnique().HasDatabaseName("ux_users_normalized_user_name");
            user.HasIndex(u => u.NormalizedEmail).IsUnique().HasDatabaseName("ux_users_normalized_email");
        });

        modelBuilder.Entity<IdentityUserToken<Guid>>(token =>
        {
            token.ToTable("user_tokens");
            token.HasKey(t => new { t.UserId, t.LoginProvider, t.Name }).HasName("pk_user_tokens");
            token.Property(t => t.UserId).HasColumnName("user_id");
            token.Property(t => t.LoginProvider).HasColumnName("login_provider").HasMaxLength(128);
            token.Property(t => t.Name).HasColumnName("name").HasMaxLength(128);
            token.Property(t => t.Value).HasColumnName("value");
            token.HasOne<DocRelayUser>().WithMany().HasForeignKey(t => t.UserId)
                .HasConstraintName("fk_user_tokens_users").OnDelete(DeleteBehavior.Restrict);
        });
    }
}
