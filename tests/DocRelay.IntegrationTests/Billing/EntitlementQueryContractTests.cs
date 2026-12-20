using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// ENT-00 T-02: the implementation contract of <see cref="IEntitlementQuery"/> (the ENT-00 evidence record §6.1), on real
/// PostgreSQL with the real tenant unit of work. Every provider passes it: B01's <see cref="SubscriptionEntitlementQuery"/>,
/// which replaced ENT-00's fail-closed default (OD-B01-7), implements the data-reading hooks and cases (e)–(h) (B01 EQ-1..EQ-6). The hooks throw unless overridden, so a data-reading provider that does not implement them fails these
/// cases instead of passing them vacuously (code review M1, security review m3).
/// <para>"Throws without opening a transaction" is observed: the host's runtime connections carry a unique application name,
/// so a session opened by the provider would appear in <c>pg_stat_activity</c>; and the scope's unit of work never becomes
/// active. Case (d) shows the observation is live (a unit of work does open a session).</para>
/// </summary>
public abstract class EntitlementQueryContractTests(PostgresFixture fixture) : IAsyncLifetime
{
    private EntitlementTestKit _kit = null!;

    /// <summary>The isolated database of this test class (for the data-reading hooks).</summary>
    protected IsolatedDatabase Db => _kit.Db;
    private TestApiHost _host = null!;
    private string _application = null!;

    /// <summary>The provider under test, resolved from the request scope it runs in.</summary>
    protected abstract IEntitlementQuery Create(IServiceProvider scoped);

    /// <summary>False for a provider that reads no data: cases (e)–(g) are then not applicable.</summary>
    protected abstract bool ReadsData { get; }

    /// <summary>(e)/(f)/(h) hook: grant <paramref name="dimension"/> to <paramref name="workspaceId"/> only (B01).</summary>
    protected virtual Task GrantAsync(IServiceProvider services, Guid workspaceId, EntitlementDimension dimension) =>
        throw new NotSupportedException("A data-reading provider must implement GrantAsync (ENT-00 T-02).");

    /// <summary>(h) hook: withdraw that grant (B01).</summary>
    protected virtual Task RevokeAsync(IServiceProvider services, Guid workspaceId, EntitlementDimension dimension) =>
        throw new NotSupportedException("A data-reading provider must implement RevokeAsync (ENT-00 T-02).");

    /// <summary>
    /// (g) hook: make the <b>provider's own</b> data access fail, applied to a host's composition (B01). It must not break the
    /// executor's connection: case (g) asserts that the provider was entered.
    /// </summary>
    protected virtual void InjectFault(IServiceCollection services) =>
        throw new NotSupportedException("A data-reading provider must implement InjectFault (ENT-00 T-02).");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _kit = await EntitlementTestKit.CreateAsync(fixture, GetType().Name);
        _application = $"ent00-t02-{Guid.NewGuid():N}"[..30];
        _host = await _kit.Workspaces.StartAsync(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{BuildingBlocks.Infrastructure.Persistence.PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] =
                $"{_kit.Db.RuntimeConnectionString};Application Name={_application}",
        }, generateKeys: false, durableIdempotency: true);
    }

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private Task<long> SessionsAsync() => Admin.ScalarAsync<long>(_kit.Db,
        "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND application_name = $1", _application);

    private (IServiceScope Scope, IEntitlementQuery Provider, ITenantUnitOfWork UnitOfWork) Scope(Guid? enter, TestApiHost? host = null)
    {
        var scope = (host ?? _host).Services.CreateScope();
        if (enter is { } id)
        {
            scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(id);
        }

        return (scope, Create(scope.ServiceProvider), scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>());
    }

    /// <summary>
    /// (a) workspace entered, no unit of work; (b) nothing entered. A unit of work cannot be active without an entered workspace
    /// (the executor refuses), so "active unit of work, no workspace" is proven at unit level (U-03) (code review M5).
    /// </summary>
    [Fact]
    public async Task T_02_a_b_without_a_unit_of_work_or_without_a_workspace_it_throws_and_opens_nothing()
    {
        Assert.Equal(0, await SessionsAsync());
        foreach (var enter in new Guid?[] { _kit.WorkspaceId, null })
        {
            var (scope, provider, unitOfWork) = Scope(enter);
            using (scope)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CheckAsync(EntitlementDimension.InviteMember, Ct));
                Assert.False(unitOfWork.IsActive);
            }
        }

        Assert.Equal(0, await SessionsAsync());
    }

    [Fact]
    public async Task T_02_c_a_cancelled_token_throws_and_never_answers()
    {
        var (scope, provider, unitOfWork) = Scope(_kit.WorkspaceId);
        using (scope)
        {
            using var cancelled = new CancellationTokenSource();
            await unitOfWork.ExecuteAsync(async _ =>
            {
                await cancelled.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.CheckAsync(EntitlementDimension.CreateBatch, cancelled.Token));
                return TransactionOutcome.Rollback(true);
            }, Ct);
        }
    }

    [Fact]
    public async Task T_02_d_with_nothing_configured_every_dimension_is_None_inside_the_unit_of_work()
    {
        var (scope, provider, unitOfWork) = Scope(_kit.WorkspaceId);
        using (scope)
        {
            var decisions = await unitOfWork.ExecuteAsync(async ct =>
            {
                var answers = new List<EntitlementDecision>();
                foreach (var dimension in EntitlementDimension.All)
                {
                    answers.Add(await provider.CheckAsync(dimension, ct));
                }

                return TransactionOutcome.Rollback(answers);
            }, Ct);
            Assert.Equal(Enumerable.Repeat(EntitlementDecision.None, EntitlementDimension.All.Count), decisions);
        }

        Assert.True(await SessionsAsync() >= 1, "the unit of work opened a session, so the (a)/(b) observation is live");
    }

    [Fact]
    public async Task T_02_e_f_a_grant_for_one_workspace_is_invisible_in_another_and_an_unconfigured_dimension_is_None()
    {
        Assert.SkipUnless(ReadsData, "N/A: this provider reads no data. Mandatory for B01's provider (ENT-00 T-02 (e), (f)).");
        var other = await EntitlementTestKit.OwnerWithWorkspaceAsync(_kit.Workspaces, _host);
        await GrantAsync(_host.Services, _kit.WorkspaceId, EntitlementDimension.InviteMember);
        foreach (var (workspace, dimension, expected) in new[]
                 {
                     (_kit.WorkspaceId, EntitlementDimension.InviteMember, EntitlementDecision.Granted),
                     (other.WorkspaceId, EntitlementDimension.InviteMember, EntitlementDecision.None),
                     (_kit.WorkspaceId, EntitlementDimension.CreateCheckout, EntitlementDecision.None),
                 })
        {
            var (scope, provider, unitOfWork) = Scope(workspace);
            using (scope)
            {
                Assert.Equal(expected, await unitOfWork.ExecuteAsync(async ct => TransactionOutcome.Rollback(await provider.CheckAsync(dimension, ct)), Ct));
            }
        }
    }

    [Fact]
    public async Task T_02_g_a_data_access_failure_throws_and_is_never_Granted()
    {
        Assert.SkipUnless(ReadsData, "N/A: this provider reads no data. Mandatory for B01's provider (ENT-00 T-02 (g)).");
        var faulty = await _kit.Workspaces.StartAsync(afterComposition: InjectFault, generateKeys: false, durableIdempotency: true);
        await GrantAsync(faulty.Services, _kit.WorkspaceId, EntitlementDimension.InviteMember);
        var (scope, provider, unitOfWork) = Scope(_kit.WorkspaceId, faulty);
        using (scope)
        {
            EntitlementDecision? decision = null;
            Exception? fault = null;
            var entered = false;
            try
            {
                decision = await unitOfWork.ExecuteAsync(async ct =>
                {
                    entered = true; // the unit of work opened: the failure below is the provider's
                    return TransactionOutcome.Rollback(await provider.CheckAsync(EntitlementDimension.InviteMember, ct));
                }, Ct);
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException and not OperationCanceledException)
            {
                fault = e;
            }

            Assert.True(entered, "the provider was never called");
            Assert.NotNull(fault);
            Assert.Null(decision); // never answered, so never Granted
        }
    }

    [Fact]
    public async Task T_02_h_no_result_is_cached_across_requests()
    {
        Assert.SkipUnless(ReadsData, "N/A: this provider reads no data. Mandatory for B01's provider (ENT-00 T-02 (h)).");
        var dimension = EntitlementDimension.InviteMember;
        await GrantAsync(_host.Services, _kit.WorkspaceId, dimension);
        foreach (var expected in new[] { EntitlementDecision.Granted, EntitlementDecision.None })
        {
            if (expected == EntitlementDecision.None)
            {
                await RevokeAsync(_host.Services, _kit.WorkspaceId, dimension);
            }

            var (scope, provider, unitOfWork) = Scope(_kit.WorkspaceId);
            using (scope)
            {
                Assert.Equal(expected, await unitOfWork.ExecuteAsync(async ct => TransactionOutcome.Rollback(await provider.CheckAsync(dimension, ct)), Ct));
            }
        }
    }
}

/// <summary>
/// B01 EQ-1..EQ-6: the production provider passes the provider contract with <see cref="EntitlementQueryContractTests.ReadsData"/>.
/// The hooks write synthetic billing rows as the database administrator (the runtime role may not insert an entitlement for a
/// workspace it is not provisioning): <see cref="GrantAsync"/> an unexpired internal trial whose features list only the granted
/// operation; <see cref="RevokeAsync"/> an empty operation list; <see cref="InjectFault"/> fails only the provider's own locking
/// statement, before it is sent, so the executor's connection stays usable.
/// </summary>
public sealed class SubscriptionEntitlementQueryContractTests(PostgresFixture fixture) : EntitlementQueryContractTests(fixture)
{
    protected override bool ReadsData => true;

    protected override IEntitlementQuery Create(IServiceProvider scoped)
    {
        var provider = scoped.GetRequiredService<IEntitlementQuery>();
        Assert.IsType<SubscriptionEntitlementQuery>(provider); // the production registration, not a double
        return provider;
    }

    protected override Task GrantAsync(IServiceProvider services, Guid workspaceId, EntitlementDimension dimension) =>
        BillingFixtures.GrantTrialAsync(Db, workspaceId, [dimension.OperationName]);

    protected override Task RevokeAsync(IServiceProvider services, Guid workspaceId, EntitlementDimension dimension) =>
        BillingFixtures.SetOperationsAsync(Db, workspaceId, []);

    protected override void InjectFault(IServiceCollection services) =>
        services.ConfigureDbContext<BillingDbContext>((_, options) => options.AddInterceptors(new FailingStatementInterceptor("FOR SHARE OF e")));
}
