using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Abuse;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Consent;
using DocRelay.Identity.Infrastructure.Mfa;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Persistence.Configurations;
using DocRelay.Identity.Infrastructure.Sessions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace DocRelay.Identity.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>identity</c> schema: global control-plane data with its own access policy (ADR-015 §2 and its I01-T01
/// amendments), not tenant-filtered and without tenant RLS. At runtime it runs only on the <c>docrelay_control</c> data
/// source, inside control-plane transactions, and its writes are configured to touch only granted columns (see the
/// entity configurations). Mapping a table authorizes no read beyond the role's grants.
/// </summary>
public sealed class IdentityModuleDbContext(DbContextOptions<IdentityModuleDbContext> options) : ModuleDbContext(options)
{
    public const string SchemaName = "identity";

    public override string Schema => SchemaName;

    internal DbSet<DocRelayUser> Users => Set<DocRelayUser>();

    internal DbSet<IdentityUserToken<Guid>> UserTokens => Set<IdentityUserToken<Guid>>();

    internal DbSet<OutboundMessage> OutboundMessages => Set<OutboundMessage>();

    internal DbSet<ConsentRecord> ConsentRecords => Set<ConsentRecord>();

    internal DbSet<RequestQuotaWindow> RequestQuotas => Set<RequestQuotaWindow>();

    internal DbSet<BusinessSession> Sessions => Set<BusinessSession>();

    internal DbSet<MfaAuthenticatorRow> MfaAuthenticators => Set<MfaAuthenticatorRow>();

    internal DbSet<MfaSetupRow> MfaSetups => Set<MfaSetupRow>();

    internal DbSet<MfaRecoveryCodeRow> MfaRecoveryCodes => Set<MfaRecoveryCodeRow>();

    internal DbSet<MfaChallengeRow> MfaChallenges => Set<MfaChallengeRow>();

    internal DbSet<MfaFailureBudgetRow> MfaFailureBudgets => Set<MfaFailureBudgetRow>();

    internal DbSet<StepUpGrantRow> StepUpGrants => Set<StepUpGrantRow>();

    /// <summary>
    /// No foreign-key index by convention: the approved schema indexes exactly what it reads (ADR-015 §8: outbound rows
    /// are read by status and lease, never by account; the token row's primary key already starts with its account id).
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>();
    }

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfiguration(new DocRelayUserConfiguration());
        modelBuilder.ApplyConfiguration(new UserTokenConfiguration());
        modelBuilder.ApplyConfiguration(new OutboundMessageConfiguration());
        modelBuilder.ApplyConfiguration(new ConsentRecordConfiguration());
        modelBuilder.ApplyConfiguration(new RequestQuotaWindowConfiguration());
        modelBuilder.ApplyConfiguration(new BusinessSessionConfiguration());
        modelBuilder.ApplyConfiguration(new MfaAuthenticatorConfiguration());
        modelBuilder.ApplyConfiguration(new MfaSetupConfiguration());
        modelBuilder.ApplyConfiguration(new MfaRecoveryCodeConfiguration());
        modelBuilder.ApplyConfiguration(new MfaChallengeConfiguration());
        modelBuilder.ApplyConfiguration(new MfaFailureBudgetConfiguration());
        modelBuilder.ApplyConfiguration(new StepUpGrantConfiguration());
    }
}
