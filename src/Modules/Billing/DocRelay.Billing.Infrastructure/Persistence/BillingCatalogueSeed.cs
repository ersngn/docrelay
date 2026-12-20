using Microsoft.EntityFrameworkCore;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>
/// The catalogue seed (B01 OD-B01-1 b, OD-B01-2, OD-B01-4): SAD §11's plan hypotheses as revision 1, monthly TRY and USD prices
/// in minor units, no provider ids, every plan <b>inactive</b> and every revision <b>unpublished</b> (<c>published_at</c> null),
/// so nothing is offered, listed or published (ADR-011 §3; security review M-1: activating a plan later never lists these).
/// The trial references the Professional revision-1 price of its region regardless of <c>active</c>. Storage is decimal
/// (1 GB = 10⁹ bytes). Fixed UUIDv5 identifiers (namespace <see cref="Namespace"/>), so every installation has the same ids.
/// Commercial sign-off later activates a <b>new</b> immutable revision; this seed is never edited in place.
/// </summary>
public static class BillingCatalogueSeed
{
    public const string Namespace = "6f1c1a4e-0000-4000-8000-000000000b01";

    /// <summary>The time the seed's rows are created and its prices valid from (a fixed instant before B01); never a publication.</summary>
    public static readonly DateTimeOffset Effective = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The eight operations of the seeded plan versions; <c>CreateCheckout</c> is not granted until B03 (OD-B01-4).</summary>
    public const string Features =
        """{"operations":["InviteMember","AcceptInvitation","CreateCollectionDraft","SendCollection","ReopenCollection","CreateBatch","RetryBatchItems","InitializeUpload"],"storageOverageBasisPoints":1000}""";

    public static readonly Guid StarterPlan = Guid.Parse("023ae423-c7c7-53de-bb63-6caefa2f8d59");
    public static readonly Guid ProfessionalPlan = Guid.Parse("aca56d8e-ac8f-5ca3-abc5-b3edaa85ff27");
    public static readonly Guid BusinessPlan = Guid.Parse("36a73c8f-db29-5a56-991c-c4fd3406e2ba");

    public static readonly Guid StarterV1 = Guid.Parse("7e620d46-92a0-569a-8589-d2f5c19e9461");
    public static readonly Guid ProfessionalV1 = Guid.Parse("66dd124e-e17b-57a4-af8b-474cfb8f1028");
    public static readonly Guid BusinessV1 = Guid.Parse("d28a435c-293d-5cc5-b1d6-1a3d13587140");

    public static readonly Guid StarterTr = Guid.Parse("fcb811f4-29ae-53d9-b076-948b871c1080");
    public static readonly Guid StarterGlobal = Guid.Parse("59ac0095-b480-5bc4-80af-e09327d63c54");
    public static readonly Guid ProfessionalTr = Guid.Parse("3b31f7a0-e4c9-55bc-ab91-2332d994e936");
    public static readonly Guid ProfessionalGlobal = Guid.Parse("b6cb4cd6-4e62-514f-9b14-9ffb88799d0d");
    public static readonly Guid BusinessTr = Guid.Parse("7ce61ae1-0279-5e5c-aaf3-0016ee939cf6");
    public static readonly Guid BusinessGlobal = Guid.Parse("fc4b5e52-8202-5030-bbbe-fee42ad67f11");

    private const long Gigabyte = 1_000_000_000L;

    internal static void Apply(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PlanRow>().HasData(
            new PlanRow { Id = StarterPlan, Code = "starter", Name = "Starter", Active = false, CreatedAt = Effective },
            new PlanRow { Id = ProfessionalPlan, Code = "professional", Name = "Professional", Active = false, CreatedAt = Effective },
            new PlanRow { Id = BusinessPlan, Code = "business", Name = "Business", Active = false, CreatedAt = Effective });

        modelBuilder.Entity<PlanVersionRow>().HasData(
            Version(StarterV1, StarterPlan, collections: 15, seats: 1, storage: 5 * Gigabyte),
            Version(ProfessionalV1, ProfessionalPlan, collections: 75, seats: 3, storage: 25 * Gigabyte),
            Version(BusinessV1, BusinessPlan, collections: 250, seats: 10, storage: 100 * Gigabyte));

        modelBuilder.Entity<PriceRow>().HasData(
            Price(StarterTr, StarterV1, "tr", "TRY", 39_900),
            Price(StarterGlobal, StarterV1, "global", "USD", 1_900),
            Price(ProfessionalTr, ProfessionalV1, "tr", "TRY", 99_900),
            Price(ProfessionalGlobal, ProfessionalV1, "global", "USD", 4_900),
            Price(BusinessTr, BusinessV1, "tr", "TRY", 249_000),
            Price(BusinessGlobal, BusinessV1, "global", "USD", 9_900));
    }

    private static PlanVersionRow Version(Guid id, Guid plan, int collections, int seats, long storage) => new()
    {
        Id = id,
        PlanId = plan,
        Revision = 1,
        ActiveCollectionLimit = collections,
        SeatLimit = seats,
        StorageLimitBytes = storage,
        Features = Features,
        PublishedAt = null, // unpublished hypothesis (OD-B01-1 b; owner condition 2026-12-20)
        CreatedAt = Effective,
    };

    private static PriceRow Price(Guid id, Guid version, string region, string currency, long amountMinor) => new()
    {
        Id = id,
        PlanVersionId = version,
        Region = region,
        Currency = currency,
        IntervalCode = "monthly",
        AmountMinor = amountMinor,
        ValidFrom = Effective,
        CreatedAt = Effective,
    };
}
