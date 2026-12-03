using DocRelay.Identity.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// <c>identity.user_tokens</c>: the canonical Identity token row, holding the single verification-token state
/// (owner decision D6). <c>value</c> is the concurrency token: an update replaces exactly the state that was read.
/// </summary>
internal sealed class UserTokenConfiguration : IEntityTypeConfiguration<IdentityUserToken<Guid>>
{
    public void Configure(EntityTypeBuilder<IdentityUserToken<Guid>> token)
    {
        token.ToTable("user_tokens");
        token.HasKey(t => new { t.UserId, t.LoginProvider, t.Name }).HasName("pk_user_tokens");
        token.Property(t => t.UserId).HasColumnName("user_id");
        token.Property(t => t.LoginProvider).HasColumnName("login_provider").HasMaxLength(128);
        token.Property(t => t.Name).HasColumnName("name").HasMaxLength(128);
        token.Property(t => t.Value).HasColumnName("value").IsConcurrencyToken();
        token.HasOne<DocRelayUser>().WithMany().HasForeignKey(t => t.UserId)
            .HasConstraintName("fk_user_tokens_users").OnDelete(DeleteBehavior.Restrict);
    }
}
