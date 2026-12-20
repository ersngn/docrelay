using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Mfa;
using DocRelay.Identity.Infrastructure.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocRelay.Identity.Infrastructure.Persistence.Configurations;

/// <summary>
/// The I04 tables (design §5.2; ADR-015 A11). Global Identity tables like <c>identity.sessions</c>: no row-level security;
/// the boundary is the column grants of the migration script (<c>docrelay_control</c> only; no DELETE) and the monotonic
/// guards. Server times (<c>created_at</c>) and the terminal timestamps are never part of an INSERT; state changes are
/// conditional set-based updates.
/// </summary>
internal sealed class MfaAuthenticatorConfiguration : IEntityTypeConfiguration<MfaAuthenticatorRow>
{
    public void Configure(EntityTypeBuilder<MfaAuthenticatorRow> row)
    {
        row.ToTable("mfa_authenticators", t => t.HasCheckConstraint("ck_mfa_authenticators_last_used_step", "\"last_used_step\" >= 0"));
        row.HasKey(r => r.UserId).HasName("pk_mfa_authenticators");
        row.Property(r => r.UserId).HasColumnName("user_id").ValueGeneratedNever().HasColumnOrder(0);
        row.Property(r => r.ProtectedSecret).HasColumnName("protected_secret").IsRequired().HasColumnOrder(1);
        row.Property(r => r.LastUsedStep).HasColumnName("last_used_step").HasColumnOrder(2);
        row.Property(r => r.EnabledAt).HasColumnName("enabled_at").HasColumnOrder(3);
        row.Property(r => r.DisabledAt).HasColumnName("disabled_at").NotWrittenByTracking().HasColumnOrder(4);
        row.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId).HasConstraintName("fk_mfa_authenticators_users").OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MfaSetupConfiguration : IEntityTypeConfiguration<MfaSetupRow>
{
    public void Configure(EntityTypeBuilder<MfaSetupRow> row)
    {
        row.ToTable("mfa_setups", t =>
        {
            t.HasCheckConstraint("ck_mfa_setups_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_mfa_setups_times", "\"created_at\" < \"expires_at\"");
        });
        row.HasKey(r => r.Id).HasName("pk_mfa_setups");
        row.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        row.Property(r => r.UserId).HasColumnName("user_id").HasColumnOrder(1);
        row.Property(r => r.SessionId).HasColumnName("session_id").HasColumnOrder(2);
        row.Property(r => r.ProtectedSecret).HasColumnName("protected_secret").IsRequired().HasColumnOrder(3);
        row.Property(r => r.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").NotWrittenByTracking().HasColumnOrder(4);
        row.Property(r => r.ExpiresAt).HasColumnName("expires_at").HasColumnOrder(5);
        row.Property(r => r.ConsumedAt).HasColumnName("consumed_at").NotWrittenByTracking().HasColumnOrder(6);
        row.Property(r => r.SupersededAt).HasColumnName("superseded_at").NotWrittenByTracking().HasColumnOrder(7);
        row.HasIndex(r => r.SessionId).IsUnique().HasFilter("\"consumed_at\" IS NULL AND \"superseded_at\" IS NULL")
            .HasDatabaseName("ux_mfa_setups_live_session");
        row.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId).HasConstraintName("fk_mfa_setups_users").OnDelete(DeleteBehavior.Restrict);
        row.HasOne<BusinessSession>().WithMany().HasForeignKey(r => r.SessionId).HasConstraintName("fk_mfa_setups_sessions").OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MfaRecoveryCodeConfiguration : IEntityTypeConfiguration<MfaRecoveryCodeRow>
{
    public void Configure(EntityTypeBuilder<MfaRecoveryCodeRow> row)
    {
        row.ToTable("mfa_recovery_codes", t =>
        {
            t.HasCheckConstraint("ck_mfa_recovery_codes_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_mfa_recovery_codes_terminal", "\"used_at\" IS NULL OR \"revoked_at\" IS NULL");
        });
        row.HasKey(r => r.Id).HasName("pk_mfa_recovery_codes");
        row.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        row.Property(r => r.UserId).HasColumnName("user_id").HasColumnOrder(1);
        row.Property(r => r.CodeHash).HasColumnName("code_hash").HasMaxLength(256).IsRequired().HasColumnOrder(2);
        row.Property(r => r.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").NotWrittenByTracking().HasColumnOrder(3);
        row.Property(r => r.UsedAt).HasColumnName("used_at").NotWrittenByTracking().HasColumnOrder(4);
        row.Property(r => r.RevokedAt).HasColumnName("revoked_at").NotWrittenByTracking().HasColumnOrder(5);
        row.HasIndex(r => r.UserId).HasFilter("\"used_at\" IS NULL AND \"revoked_at\" IS NULL").HasDatabaseName("ix_mfa_recovery_codes_live_user");
        row.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId).HasConstraintName("fk_mfa_recovery_codes_users").OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MfaChallengeConfiguration : IEntityTypeConfiguration<MfaChallengeRow>
{
    public void Configure(EntityTypeBuilder<MfaChallengeRow> row)
    {
        row.ToTable("mfa_challenges", t =>
        {
            t.HasCheckConstraint("ck_mfa_challenges_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_mfa_challenges_binding_hash", "octet_length(\"binding_hash\") = 32");
            t.HasCheckConstraint("ck_mfa_challenges_stamp_hash", "octet_length(\"stamp_hash\") = 32");
            t.HasCheckConstraint("ck_mfa_challenges_failed_attempts", "\"failed_attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("ck_mfa_challenges_times", "\"created_at\" < \"expires_at\"");
        });
        row.HasKey(r => r.Id).HasName("pk_mfa_challenges");
        row.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        row.Property(r => r.UserId).HasColumnName("user_id").HasColumnOrder(1);
        row.Property(r => r.BindingHash).HasColumnName("binding_hash").IsRequired().HasColumnOrder(2);
        row.Property(r => r.StampHash).HasColumnName("stamp_hash").IsRequired().HasColumnOrder(3);
        row.Property(r => r.RememberMe).HasColumnName("remember_me").HasColumnOrder(4);
        row.Property(r => r.ReplacedSessionId).HasColumnName("replaced_session_id").HasColumnOrder(5);
        row.Property(r => r.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").NotWrittenByTracking().HasColumnOrder(6);
        row.Property(r => r.ExpiresAt).HasColumnName("expires_at").HasColumnOrder(7);
        row.Property(r => r.FailedAttempts).HasColumnName("failed_attempts").HasColumnOrder(8);
        row.Property(r => r.ConsumedAt).HasColumnName("consumed_at").NotWrittenByTracking().HasColumnOrder(9);
        row.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId).HasConstraintName("fk_mfa_challenges_users").OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MfaFailureBudgetConfiguration : IEntityTypeConfiguration<MfaFailureBudgetRow>
{
    public void Configure(EntityTypeBuilder<MfaFailureBudgetRow> row)
    {
        row.ToTable("mfa_failure_budgets", t =>
        {
            t.HasCheckConstraint("ck_mfa_failure_budgets_factor", "\"factor\" IN ('totp', 'recovery')");
            t.HasCheckConstraint("ck_mfa_failure_budgets_failures", "\"failures\" BETWEEN 1 AND 20");
        });
        row.HasKey(r => new { r.UserId, r.Factor }).HasName("pk_mfa_failure_budgets");
        row.Property(r => r.UserId).HasColumnName("user_id").ValueGeneratedNever().HasColumnOrder(0);
        row.Property(r => r.Factor).HasColumnName("factor").HasMaxLength(16).IsRequired().HasColumnOrder(1);
        row.Property(r => r.WindowStartedAt).HasColumnName("window_started_at").HasColumnOrder(2);
        row.Property(r => r.Failures).HasColumnName("failures").HasColumnOrder(3);
        row.Property(r => r.CooldownUntil).HasColumnName("cooldown_until").HasColumnOrder(4);
        row.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId).HasConstraintName("fk_mfa_failure_budgets_users").OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class StepUpGrantConfiguration : IEntityTypeConfiguration<StepUpGrantRow>
{
    public void Configure(EntityTypeBuilder<StepUpGrantRow> row)
    {
        row.ToTable("step_up_grants", t =>
        {
            t.HasCheckConstraint("ck_step_up_grants_id_uuidv7", "COALESCE(uuid_extract_version(\"id\"), 0) = 7");
            t.HasCheckConstraint("ck_step_up_grants_action", "\"action\" IN ('mfa.setup', 'mfa.disable')");
            t.HasCheckConstraint("ck_step_up_grants_resource", "\"action\" NOT IN ('mfa.setup', 'mfa.disable') OR \"resource_id\" IS NULL");
            t.HasCheckConstraint("ck_step_up_grants_times", "\"created_at\" < \"expires_at\"");
            t.HasCheckConstraint("ck_step_up_grants_terminal", "\"consumed_at\" IS NULL OR \"superseded_at\" IS NULL");
        });
        row.HasKey(r => r.Id).HasName("pk_step_up_grants");
        row.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever().HasColumnOrder(0);
        row.Property(r => r.SessionId).HasColumnName("session_id").HasColumnOrder(1);
        row.Property(r => r.UserId).HasColumnName("user_id").HasColumnOrder(2);
        row.Property(r => r.Action).HasColumnName("action").HasMaxLength(64).IsRequired().HasColumnOrder(3);
        row.Property(r => r.ResourceId).HasColumnName("resource_id").HasColumnOrder(4);
        row.Property(r => r.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("clock_timestamp()").NotWrittenByTracking().HasColumnOrder(5);
        row.Property(r => r.ExpiresAt).HasColumnName("expires_at").HasColumnOrder(6);
        row.Property(r => r.ConsumedAt).HasColumnName("consumed_at").NotWrittenByTracking().HasColumnOrder(7);
        row.Property(r => r.SupersededAt).HasColumnName("superseded_at").NotWrittenByTracking().HasColumnOrder(8);
        row.HasIndex(r => new { r.SessionId, r.Action }).IsUnique()
            .HasFilter("\"resource_id\" IS NULL AND \"consumed_at\" IS NULL AND \"superseded_at\" IS NULL").HasDatabaseName("ux_step_up_grants_live");
        row.HasIndex(r => new { r.SessionId, r.Action, r.ResourceId }).IsUnique()
            .HasFilter("\"resource_id\" IS NOT NULL AND \"consumed_at\" IS NULL AND \"superseded_at\" IS NULL").HasDatabaseName("ux_step_up_grants_live_resource");
        row.HasOne<DocRelayUser>().WithMany().HasForeignKey(r => r.UserId).HasConstraintName("fk_step_up_grants_users").OnDelete(DeleteBehavior.Restrict);
        row.HasOne<BusinessSession>().WithMany().HasForeignKey(r => r.SessionId).HasConstraintName("fk_step_up_grants_sessions").OnDelete(DeleteBehavior.Restrict);
    }
}
