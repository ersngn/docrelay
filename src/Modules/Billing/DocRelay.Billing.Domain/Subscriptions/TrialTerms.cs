namespace DocRelay.Billing.Domain.Subscriptions;

/// <summary>
/// The owner-approved internal trial (B01 OD-B01-2, ADR-015 §7): the Professional plan, revision 1, for 336 hours (14 days)
/// counted from provisioning, never from an earlier creation time. One internal trial per workspace, ever.
/// </summary>
public static class TrialTerms
{
    /// <summary>The internal provider of a trial subscription (no payment provider; B03 adds the provider ones).</summary>
    public const string Provider = "docrelay";

    public const string PlanCode = "professional";

    public const int PlanRevision = 1;

    public const string Interval = "monthly";

    public static readonly TimeSpan Length = TimeSpan.FromHours(336);

    /// <summary>The seat the owner occupies from creation (ADR-015 §7): the provisioning ledger key and its committed delta.</summary>
    public const string OwnerSeatOperationKey = "p:seats";

    public const string ProvisioningReason = "trial_provisioned";
}

/// <summary>
/// The billing region rule (B01 criterion 2, design §5.3): <c>TR</c> → <c>tr</c>/TRY, every other country → <c>global</c>/USD.
/// The country is the declared billing country read once at provisioning; locale, IP and client input never decide it. RG-1
/// pins that the currency agrees with the Workspaces rule for every accepted country.
/// </summary>
public static class BillingRegions
{
    public const string Turkey = "tr";
    public const string Global = "global";

    public static string RegionFor(string billingCountry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(billingCountry);
        return string.Equals(billingCountry, "TR", StringComparison.Ordinal) ? Turkey : Global;
    }

    public static string CurrencyFor(string region) => region switch
    {
        Turkey => "TRY",
        Global => "USD",
        _ => throw new ArgumentOutOfRangeException(nameof(region), "Unknown billing region."),
    };
}
