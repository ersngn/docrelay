using DocRelay.Api;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// ENT-00 T-07 (the ENT-00 evidence record §9): the real API and Worker hosts (Development, so the container validates scopes)
/// resolve exactly one entitlement port, B01's production provider (OD-B01-7: it replaced the fail-closed default), with a
/// scoped lifetime: the same instance within a scope and different instances across scopes. A singleton or an extra registration in any production module fails here.
/// </summary>
public sealed class EntitlementCompositionTests
{
    private static void AssertSingleScopedDefault(IServiceProvider root)
    {
        using var first = root.CreateScope();
        using var second = root.CreateScope();
        var all = first.ServiceProvider.GetServices<IEntitlementQuery>().ToList();
        Assert.IsType<SubscriptionEntitlementQuery>(Assert.Single(all));
        var a = first.ServiceProvider.GetRequiredService<IEntitlementQuery>();
        Assert.Same(a, first.ServiceProvider.GetRequiredService<IEntitlementQuery>());
        Assert.NotSame(a, second.ServiceProvider.GetRequiredService<IEntitlementQuery>());
    }

    /// <summary>
    /// B01: the provider depends on the Billing context, whose options need the runtime connection string. A placeholder that
    /// cannot connect is enough: resolving the provider does no I/O (ENT-00 §11).
    /// </summary>
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app";

    [Fact]
    public async Task T_07_the_production_api_host_resolves_exactly_one_scoped_production_provider()
    {
        await using var factory = new WebApplicationFactory<ApiEntryPoint>()
            .WithWebHostBuilder(static b => b.UseSetting($"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}", Unreachable));
        AssertSingleScopedDefault(factory.Services);
    }

    [Fact]
    public void T_07_the_production_worker_host_resolves_exactly_one_scoped_production_provider()
    {
        using var host = WorkerHost.CreateBuilder(["--environment", Environments.Development,
            $"--ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}", Unreachable]).Build();
        AssertSingleScopedDefault(host.Services);
    }
}
