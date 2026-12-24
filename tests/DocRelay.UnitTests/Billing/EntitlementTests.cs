using DocRelay.Billing.Contracts;
using DocRelay.Billing.Domain.Subscriptions;
using DocRelay.Billing.Infrastructure;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Workspaces.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Billing;

/// <summary>
/// ENT-00 unit level (U-02..U-05), retargeted by B01 (OD-B01-7) from the deleted fail-closed default to the production provider
/// <see cref="SubscriptionEntitlementQuery"/>, plus B01 EA-1 (effective access) and RG-1 (region rule). ENT-00's U-01 ("the
/// default answers None everywhere") described the deleted default; its successor on real PostgreSQL is EQ-1..EQ-9. The
/// transaction-bound behaviour is proven by the integration tests (EQ-*, P-*, T-*).
/// </summary>
public sealed class EntitlementTests
{
    private sealed class UnitOfWork(bool active) : ITenantUnitOfWork
    {
        public bool IsAvailable => true;

        public bool IsActive => active;

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The provider never opens a unit of work.");
    }

    private static WorkspaceScope Entered(Guid workspaceId)
    {
        var scope = new WorkspaceScope();
        scope.Enter(workspaceId);
        return scope;
    }

    /// <summary>A context that cannot connect (port 1): any data access would fail loudly, so a precondition must throw first.</summary>
    private static BillingDbContext Unreachable(IWorkspaceScope scope) => new(
        new DbContextOptionsBuilder<BillingDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app").Options, scope);

    private static SubscriptionEntitlementQuery Provider(bool active, WorkspaceScope scope) => new(Unreachable(scope), new UnitOfWork(active), scope);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void U_02_the_default_decision_is_None_and_the_decision_has_exactly_two_members()
    {
        Assert.Equal(EntitlementDecision.None, default);
        Assert.Equal(0, (int)EntitlementDecision.None);
        Assert.Equal(1, (int)EntitlementDecision.Granted);
        Assert.Equal([EntitlementDecision.None, EntitlementDecision.Granted], Enum.GetValues<EntitlementDecision>());
    }

    [Fact]
    public void U_02_the_dimension_set_is_closed_and_complete()
    {
        Assert.Equal(9, EntitlementDimension.All.Count);
        Assert.DoesNotContain(null, EntitlementDimension.All);
        Assert.Equal(
            [
                EntitlementDimension.InviteMember, EntitlementDimension.AcceptInvitation, EntitlementDimension.CreateCollectionDraft, EntitlementDimension.SendCollection, EntitlementDimension.ReopenCollection,
                EntitlementDimension.CreateBatch, EntitlementDimension.RetryBatchItems, EntitlementDimension.InitializeUpload, EntitlementDimension.CreateCheckout,
            ],
            EntitlementDimension.All); // the order and the instances themselves, at every call (ADR019-T01 M44)
        Assert.Equal(9, EntitlementDimension.All.Select(static d => d.OperationName).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(typeof(EntitlementDimension).GetConstructors()); // no public constructor: no unknown dimension
        Assert.Equal("InviteMember", EntitlementDimension.InviteMember.ToString());
    }

    [Fact]
    public async Task U_03_a_null_dimension_or_a_cancelled_token_throws_and_never_answers()
    {
        var provider = Provider(active: true, Entered(Guid.CreateVersion7()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.CheckAsync(null!, Ct));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.CheckAsync(EntitlementDimension.InviteMember, cancelled.Token));
    }

    [Fact]
    public async Task U_03_outside_an_active_unit_of_work_or_without_an_entered_workspace_the_provider_throws_before_any_data_access()
    {
        var noUnitOfWork = Provider(active: false, Entered(Guid.CreateVersion7()));
        var e1 = await Assert.ThrowsAsync<InvalidOperationException>(() => noUnitOfWork.CheckAsync(EntitlementDimension.CreateBatch, Ct));
        Assert.Contains("tenant unit of work", e1.Message, StringComparison.Ordinal); // the precondition, not a connection failure

        var noScope = Provider(active: true, new WorkspaceScope());
        var e2 = await Assert.ThrowsAsync<InvalidOperationException>(() => noScope.CheckAsync(EntitlementDimension.CreateBatch, Ct));
        Assert.Contains("tenant unit of work", e2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void U_04_the_provider_depends_only_on_the_billing_context_the_unit_of_work_and_the_scope()
    {
        var constructor = Assert.Single(typeof(SubscriptionEntitlementQuery).GetConstructors());
        Assert.Equal([typeof(BillingDbContext), typeof(ITenantUnitOfWork), typeof(IWorkspaceScope)],
            constructor.GetParameters().Select(static p => p.ParameterType));
    }

    [Fact]
    public void U_05_the_billing_module_registers_exactly_one_scoped_provider_and_refuses_an_earlier_registration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DocRelayRuntime"] = "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app",
        }).Build();

        var services = new ServiceCollection();
        new BillingModule().AddServices(services, configuration);
        var registered = Assert.Single(services, static d => d.ServiceType == typeof(IEntitlementQuery));
        Assert.Equal(typeof(SubscriptionEntitlementQuery), registered.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, registered.Lifetime);

        var earlier = new ServiceCollection();
        earlier.AddScoped<IEntitlementQuery, SubscriptionEntitlementQuery>();
        var refused = Assert.Throws<InvalidOperationException>(() => new BillingModule().AddServices(earlier, configuration));
        Assert.Contains("Billing module only", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>EA-1 (B01 §5.4): the strict boundary <c>now &lt; trialEnd</c>; an ended subscription; unknown statuses.</summary>
    [Fact]
    public void EA_1_effective_access_is_entitled_strictly_before_the_trial_end_and_fail_closed_otherwise()
    {
        var end = new DateTimeOffset(2027, 1, 3, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(AccessState.Entitled, EffectiveAccess.Of("trialing", end, null, end.AddTicks(-10))); // 1 µs before
        Assert.Equal(AccessState.Expired, EffectiveAccess.Of("trialing", end, null, end));
        Assert.Equal(AccessState.Expired, EffectiveAccess.Of("trialing", null, null, end)); // no end: never entitled
        Assert.Equal(AccessState.Ended, EffectiveAccess.Of("trialing", end, end.AddDays(-1), end.AddDays(-2)));
        foreach (var status in new[] { "active", "past_due", "suspended", "cancelled", "expired", "TRIALING", "", null })
        {
            Assert.Equal(AccessState.NotEntitled, EffectiveAccess.Of(status, end, null, end.AddDays(-1)));
        }

        Assert.Equal("expired", EffectiveAccess.WireStatus("trialing", end, null, end));
        Assert.Equal("trialing", EffectiveAccess.WireStatus("trialing", end, null, end.AddTicks(-10)));
        Assert.Equal("active", EffectiveAccess.WireStatus("active", null, null, end));
    }

    /// <summary>
    /// RG-1 (B01 §5.3, criterion 2): for every country W01 accepts, the trial region's currency equals the workspace's recorded
    /// currency rule (<see cref="WorkspaceRules.CurrencyFor"/>); only TR is the TR region.
    /// </summary>
    [Fact]
    public void RG_1_the_billing_region_agrees_with_the_workspace_currency_for_every_accepted_country()
    {
        Assert.True(WorkspaceRules.Countries.Count > 100);
        foreach (var country in WorkspaceRules.Countries)
        {
            var region = BillingRegions.RegionFor(country);
            Assert.Equal(WorkspaceRules.CurrencyFor(country), BillingRegions.CurrencyFor(region));
            Assert.Equal(country == "TR", region == BillingRegions.Turkey);
        }

        Assert.Equal("global", BillingRegions.RegionFor("tr")); // ISO codes are upper case; no case folding
    }
}
