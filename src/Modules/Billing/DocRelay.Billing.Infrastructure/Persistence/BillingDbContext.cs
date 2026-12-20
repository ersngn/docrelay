using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>
/// Owns the <c>billing</c> schema (B01 design §5.2). EF Core models the tables, keys, CHECKs, indexes and the catalogue seed.
/// <list type="bullet">
/// <item><b>Global catalogue</b> (<c>plans</c>, <c>plan_versions</c>, <c>prices</c>): no workspace, no RLS (reviewed in
/// <c>CatalogInvariants.GlobalTablesWithoutRls</c>), immutable at runtime (the runtime role may only read it). The seed is SAD
/// §11 revision 1, <b>inactive</b> (OD-B01-1 b): nothing is offered or published.</item>
/// <item><b>Tenant tables</b> (<c>subscriptions</c>, <c>entitlements</c>, <c>usage_accounts</c>, <c>usage_reservations</c>,
/// <c>usage_ledger</c>): ENABLE + FORCE RLS with <c>tenant_scope</c>, the registry FK and composite keys, minimal column
/// grants, no DELETE. Security and every tenant foreign key are reviewed SQL in the frozen scripts of
/// <c>BillingTrialsAndUsage</c>.</item>
/// </list>
/// EF never sends a column the runtime role may not insert (the provider-lifecycle columns of a subscription belong to B03).
/// No <c>SaveChanges*</c> override (ADR-019 §2.5.5).
/// </summary>
public sealed class BillingDbContext(DbContextOptions<BillingDbContext> options, IWorkspaceScope workspaceScope)
    : TenantDbContext(options, workspaceScope)
{
    public const string SchemaName = "billing";

    /// <summary>One internal trial per workspace, ever (I-B1, PV-6).</summary>
    public const string InternalTrialUnique = "ux_billing_subscriptions_internal_trial";

    /// <summary>At most one open subscription per workspace (I-B1).</summary>
    public const string OpenSubscriptionUnique = "ux_billing_subscriptions_open";

    /// <summary>
    /// The features shape (design §5.2, G-4), shared by plan versions and entitlement snapshots. At runtime a missing or invalid
    /// value still means "not granted" and "no allowance"; the CHECK only keeps malformed rows out.
    /// </summary>
    internal const string FeaturesCheck =
        "jsonb_typeof(features) = 'object' AND jsonb_typeof(features -> 'operations') = 'array' AND jsonb_typeof(features -> 'storageOverageBasisPoints') = 'number' AND (features ->> 'storageOverageBasisPoints')::numeric BETWEEN 0 AND 10000";

    public override string Schema => SchemaName;

    public DbSet<PlanRow> Plans => Set<PlanRow>();

    public DbSet<PlanVersionRow> PlanVersions => Set<PlanVersionRow>();

    public DbSet<PriceRow> Prices => Set<PriceRow>();

    public DbSet<SubscriptionRow> Subscriptions => Set<SubscriptionRow>();

    public DbSet<EntitlementRow> Entitlements => Set<EntitlementRow>();

    public DbSet<UsageAccountRow> UsageAccounts => Set<UsageAccountRow>();

    public DbSet<UsageReservationRow> UsageReservations => Set<UsageReservationRow>();

    public DbSet<UsageLedgerRow> UsageLedger => Set<UsageLedgerRow>();

    protected override void ConfigureModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ConfigureCatalogue(modelBuilder);
        ConfigureSubscriptions(modelBuilder);
        ConfigureUsage(modelBuilder);
        BillingCatalogueSeed.Apply(modelBuilder);
    }

    private static void ConfigureCatalogue(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PlanRow>(e =>
        {
            e.ToTable("plans", t => t.HasCheckConstraint("ck_plans_code", "code IN ('starter', 'professional', 'business')"));
            e.HasKey(x => x.Id).HasName("pk_plans");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Code).HasColumnName("code").HasMaxLength(50).IsRequired();
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
            e.Property(x => x.Active).HasColumnName("active").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => x.Code).HasName("uq_billing_plans_code");
        });

        modelBuilder.Entity<PlanVersionRow>(e =>
        {
            e.ToTable("plan_versions", t =>
            {
                t.HasCheckConstraint("ck_plan_versions_revision", "revision > 0");
                t.HasCheckConstraint("ck_plan_versions_limits", "active_collection_limit >= 0 AND seat_limit >= 0 AND storage_limit_bytes >= 0");
                t.HasCheckConstraint("ck_plan_versions_features", FeaturesCheck);
            });
            e.HasKey(x => x.Id).HasName("pk_plan_versions");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.PlanId).HasColumnName("plan_id").IsRequired();
            e.Property(x => x.Revision).HasColumnName("revision").IsRequired();
            e.Property(x => x.ActiveCollectionLimit).HasColumnName("active_collection_limit").IsRequired();
            e.Property(x => x.SeatLimit).HasColumnName("seat_limit").IsRequired();
            e.Property(x => x.StorageLimitBytes).HasColumnName("storage_limit_bytes").IsRequired();
            e.Property(x => x.Features).HasColumnName("features").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.PublishedAt).HasColumnName("published_at"); // null: unpublished (OD-B01-1 b)
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.PlanId, x.Revision }).HasName("uq_billing_plan_versions_revision");
            e.HasOne<PlanRow>().WithMany().HasForeignKey(x => x.PlanId).HasConstraintName("fk_billing_plan_versions_plan_id")
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PriceRow>(e =>
        {
            e.ToTable("prices", t =>
            {
                t.HasCheckConstraint("ck_prices_region", "region IN ('tr', 'global')");
                t.HasCheckConstraint("ck_prices_interval", "interval_code IN ('monthly', 'yearly')");
                t.HasCheckConstraint("ck_prices_region_currency", "(region = 'tr' AND currency = 'TRY') OR (region = 'global' AND currency = 'USD')");
                // Bounded so the keyset position of listEligiblePrices (amount, id) is exact (design §5.8).
                t.HasCheckConstraint("ck_prices_amount", "amount_minor >= 0 AND amount_minor <= 1000000000000000");
                t.HasCheckConstraint("ck_prices_validity", "valid_to IS NULL OR valid_to > valid_from");
            });
            e.HasKey(x => x.Id).HasName("pk_prices");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.PlanVersionId).HasColumnName("plan_version_id").IsRequired();
            e.Property(x => x.Region).HasColumnName("region").HasMaxLength(48).IsRequired();
            e.Property(x => x.Currency).HasColumnName("currency").HasColumnType("char(3)").IsRequired();
            e.Property(x => x.IntervalCode).HasColumnName("interval_code").HasMaxLength(48).IsRequired();
            e.Property(x => x.AmountMinor).HasColumnName("amount_minor").IsRequired();
            e.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(40);
            e.Property(x => x.ProviderPriceId).HasColumnName("provider_price_id").HasMaxLength(180);
            e.Property(x => x.ValidFrom).HasColumnName("valid_from").IsRequired();
            e.Property(x => x.ValidTo).HasColumnName("valid_to");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.PlanVersionId, x.Region, x.IntervalCode, x.ValidFrom }).HasName("uq_billing_prices_validity");
            e.HasOne<PlanVersionRow>().WithMany().HasForeignKey(x => x.PlanVersionId)
                .HasConstraintName("fk_billing_prices_plan_version_id").OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureSubscriptions(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SubscriptionRow>(e =>
        {
            e.ToTable("subscriptions", t =>
            {
                t.HasCheckConstraint("ck_subscriptions_status", "status IN ('trialing', 'active', 'past_due', 'suspended', 'cancelled', 'expired')");
                t.HasCheckConstraint("ck_subscriptions_version", "version > 0");
                t.HasCheckConstraint("ck_subscriptions_period", "period_end > period_start");
                t.HasCheckConstraint("ck_subscriptions_trial_end", "status <> 'trialing' OR trial_end IS NOT NULL");
            });
            e.HasKey(x => x.Id).HasName("pk_subscriptions");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.PriceId).HasColumnName("price_id").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired();
            e.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(40).IsRequired();
            e.Property(x => x.ProviderSubscriptionId).HasColumnName("provider_subscription_id").HasMaxLength(180);
            e.Property(x => x.PeriodStart).HasColumnName("period_start").IsRequired();
            e.Property(x => x.PeriodEnd).HasColumnName("period_end").IsRequired();
            e.Property(x => x.TrialEnd).HasColumnName("trial_end");
            e.Property(x => x.GraceUntil).HasColumnName("grace_until");
            e.Property(x => x.CancelAtPeriodEnd).HasColumnName("cancel_at_period_end").HasDefaultValue(false).ValueGeneratedNever();
            e.Property(x => x.EndedAt).HasColumnName("ended_at");
            e.Property(x => x.ProviderUpdatedAt).HasColumnName("provider_updated_at");
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();

            // The runtime role may INSERT only the provisioning columns (design §5.2): EF never sends the provider-lifecycle ones.
            foreach (var name in new[]
                     {
                         nameof(SubscriptionRow.ProviderSubscriptionId), nameof(SubscriptionRow.GraceUntil), nameof(SubscriptionRow.EndedAt),
                         nameof(SubscriptionRow.ProviderUpdatedAt),
                     })
            {
                e.Property(name).Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            }

            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_billing_subscriptions_workspace_id");
            e.HasIndex(x => new { x.Provider, x.ProviderSubscriptionId }).HasDatabaseName("ux_billing_subscriptions_provider").IsUnique();
            e.HasIndex(x => x.WorkspaceId, OpenSubscriptionUnique).HasDatabaseName(OpenSubscriptionUnique).IsUnique().HasFilter("ended_at IS NULL");
            e.HasIndex(x => x.WorkspaceId, InternalTrialUnique).HasDatabaseName(InternalTrialUnique).IsUnique().HasFilter("provider = 'docrelay'");
            e.HasIndex(x => x.PriceId).HasDatabaseName("ix_billing_subscriptions_price_id");
        });

        modelBuilder.Entity<EntitlementRow>(e =>
        {
            e.ToTable("entitlements", t =>
            {
                t.HasCheckConstraint("ck_entitlements_version", "version > 0");
                t.HasCheckConstraint("ck_entitlements_limits", "active_collection_limit >= 0 AND seat_limit >= 0 AND storage_limit_bytes >= 0");
                t.HasCheckConstraint("ck_entitlements_features", FeaturesCheck);
            });
            e.HasKey(x => x.Id).HasName("pk_entitlements");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.SubscriptionId).HasColumnName("subscription_id").IsRequired();
            e.Property(x => x.PlanVersionId).HasColumnName("plan_version_id").IsRequired();
            e.Property(x => x.ActiveCollectionLimit).HasColumnName("active_collection_limit").IsRequired();
            e.Property(x => x.SeatLimit).HasColumnName("seat_limit").IsRequired();
            e.Property(x => x.StorageLimitBytes).HasColumnName("storage_limit_bytes").IsRequired();
            e.Property(x => x.Features).HasColumnName("features").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_billing_entitlements_workspace_id");
            e.HasAlternateKey(x => x.WorkspaceId).HasName("uq_billing_entitlements_workspace");
            e.HasIndex(x => new { x.WorkspaceId, x.SubscriptionId }).HasDatabaseName("ix_billing_entitlements_subscription_id");
            e.HasIndex(x => x.PlanVersionId).HasDatabaseName("ix_billing_entitlements_plan_version_id");
        });
    }

    private static void ConfigureUsage(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UsageAccountRow>(e =>
        {
            e.ToTable("usage_accounts", t =>
            {
                t.HasCheckConstraint("ck_usage_accounts_dimension", "dimension IN ('seats', 'active_collections', 'storage_bytes')");
                t.HasCheckConstraint("ck_usage_accounts_version", "version > 0");
                t.HasCheckConstraint("ck_usage_accounts_counters", "committed >= 0 AND reserved >= 0");
            });
            e.HasKey(x => x.Id).HasName("pk_usage_accounts");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Dimension).HasColumnName("dimension").HasMaxLength(48).IsRequired();
            e.Property(x => x.Committed).HasColumnName("committed").HasDefaultValue(0L).ValueGeneratedNever();
            e.Property(x => x.Reserved).HasColumnName("reserved").HasDefaultValue(0L).ValueGeneratedNever();
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_billing_usage_accounts_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Dimension }).HasName("uq_billing_usage_accounts_dimension");
        });

        modelBuilder.Entity<UsageReservationRow>(e =>
        {
            e.ToTable("usage_reservations", t =>
            {
                t.HasCheckConstraint("ck_usage_reservations_status", "status IN ('reserved', 'committed', 'released', 'expired')");
                t.HasCheckConstraint("ck_usage_reservations_admission", "admission IN ('new_start', 'existing_delivery')");
                t.HasCheckConstraint("ck_usage_reservations_version", "version > 0");
                t.HasCheckConstraint("ck_usage_reservations_quantity", "quantity > 0");
            });
            e.HasKey(x => x.Id).HasName("pk_usage_reservations");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.UsageAccountId).HasColumnName("usage_account_id").IsRequired();
            e.Property(x => x.ResourceId).HasColumnName("resource_id").IsRequired();
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(180).IsRequired();
            e.Property(x => x.Admission).HasColumnName("admission").HasMaxLength(48).IsRequired();
            e.Property(x => x.Quantity).HasColumnName("quantity").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(48).IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1L).ValueGeneratedNever();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_billing_usage_reservations_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.IdempotencyKey }).HasName("uq_billing_usage_reservations_key");
            e.HasIndex(x => new { x.WorkspaceId, x.UsageAccountId }).HasDatabaseName("ix_billing_usage_reservations_account");
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.ExpiresAt }).HasDatabaseName("ix_billing_usage_reservations_1");
        });

        modelBuilder.Entity<UsageLedgerRow>(e =>
        {
            e.ToTable("usage_ledger", t => t.HasCheckConstraint("ck_usage_ledger_delta", "committed_delta <> 0 OR reserved_delta <> 0"));
            e.HasKey(x => x.Id).HasName("pk_usage_ledger");
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.UsageAccountId).HasColumnName("usage_account_id").IsRequired();
            e.Property(x => x.ReservationId).HasColumnName("reservation_id");
            e.Property(x => x.OperationKey).HasColumnName("operation_key").HasMaxLength(180).IsRequired();
            e.Property(x => x.CommittedDelta).HasColumnName("committed_delta").IsRequired();
            e.Property(x => x.ReservedDelta).HasColumnName("reserved_delta").IsRequired();
            e.Property(x => x.ReasonCode).HasColumnName("reason_code").HasMaxLength(80).IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.WorkspaceId, x.Id }).HasName("uq_billing_usage_ledger_workspace_id");
            e.HasAlternateKey(x => new { x.WorkspaceId, x.OperationKey }).HasName("uq_billing_usage_ledger_operation_key");
            e.HasIndex(x => new { x.WorkspaceId, x.UsageAccountId }).HasDatabaseName("ix_billing_usage_ledger_account");
            e.HasIndex(x => new { x.WorkspaceId, x.ReservationId }).HasDatabaseName("ix_billing_usage_ledger_reservation");
        });
    }
}
