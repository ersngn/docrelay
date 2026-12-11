using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Billing;

/// <summary>
/// ENT-00 unit level (the ENT-00 evidence record §9: U-01..U-05): the fail-closed contract types and the default provider. The
/// transaction-bound behaviour on PostgreSQL is proven by the integration tests (P-*, T-*).
/// </summary>
public sealed class EntitlementTests
{
    private sealed class UnitOfWork(bool active) : ITenantUnitOfWork
    {
        public bool IsAvailable => true;

        public bool IsActive => active;

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The default provider never opens a unit of work.");
    }

    private static WorkspaceScope Entered(Guid workspaceId)
    {
        var scope = new WorkspaceScope();
        scope.Enter(workspaceId);
        return scope;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task U_01_the_default_answers_None_for_every_dimension_in_every_workspace()
    {
        foreach (var workspace in new[] { Guid.CreateVersion7(), Guid.CreateVersion7() })
        {
            var provider = new NoEntitlementQuery(new UnitOfWork(active: true), Entered(workspace));
            foreach (var dimension in EntitlementDimension.All)
            {
                Assert.Equal(EntitlementDecision.None, await provider.CheckAsync(dimension, Ct));
            }
        }
    }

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
        Assert.Equal(9, EntitlementDimension.All.Select(static d => d.OperationName).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(typeof(EntitlementDimension).GetConstructors()); // no public constructor: no unknown dimension
        Assert.Equal("InviteMember", EntitlementDimension.InviteMember.ToString());
    }

    [Fact]
    public async Task U_03_a_null_dimension_or_a_cancelled_token_throws_and_never_answers()
    {
        var provider = new NoEntitlementQuery(new UnitOfWork(active: true), Entered(Guid.CreateVersion7()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.CheckAsync(null!, Ct));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.CheckAsync(EntitlementDimension.InviteMember, cancelled.Token));
    }

    [Fact]
    public async Task U_03_outside_an_active_unit_of_work_or_without_an_entered_workspace_the_default_throws()
    {
        var noUnitOfWork = new NoEntitlementQuery(new UnitOfWork(active: false), Entered(Guid.CreateVersion7()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => noUnitOfWork.CheckAsync(EntitlementDimension.CreateBatch, Ct));

        var noScope = new NoEntitlementQuery(new UnitOfWork(active: true), new WorkspaceScope());
        await Assert.ThrowsAsync<InvalidOperationException>(() => noScope.CheckAsync(EntitlementDimension.CreateBatch, Ct));
    }

    [Fact]
    public void U_04_the_default_depends_only_on_the_unit_of_work_and_the_scope_and_reads_no_data()
    {
        var constructor = Assert.Single(typeof(NoEntitlementQuery).GetConstructors());
        Assert.Equal([typeof(ITenantUnitOfWork), typeof(IWorkspaceScope)], constructor.GetParameters().Select(static p => p.ParameterType));
    }

    [Fact]
    public void U_05_the_billing_module_registers_exactly_one_scoped_default_and_refuses_an_earlier_registration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DocRelayRuntime"] = "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app",
        }).Build();

        var services = new ServiceCollection();
        new BillingModule().AddServices(services, configuration);
        var registered = Assert.Single(services, static d => d.ServiceType == typeof(IEntitlementQuery));
        Assert.Equal(typeof(NoEntitlementQuery), registered.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, registered.Lifetime);

        var earlier = new ServiceCollection();
        earlier.AddScoped<IEntitlementQuery, NoEntitlementQuery>();
        var refused = Assert.Throws<InvalidOperationException>(() => new BillingModule().AddServices(earlier, configuration));
        Assert.Contains("Billing module only", refused.Message, StringComparison.Ordinal);
    }
}
