using DocRelay.Api;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// ENT-00 T-07 (the ENT-00 evidence record §9): the real API and Worker hosts (Development, so the container validates scopes)
/// resolve exactly one entitlement port, the fail-closed default, with a scoped lifetime: the same instance within a scope and
/// different instances across scopes. A singleton or an extra registration in any production module fails here.
/// </summary>
public sealed class EntitlementCompositionTests
{
    private static void AssertSingleScopedDefault(IServiceProvider root)
    {
        using var first = root.CreateScope();
        using var second = root.CreateScope();
        var all = first.ServiceProvider.GetServices<IEntitlementQuery>().ToList();
        Assert.IsType<NoEntitlementQuery>(Assert.Single(all));
        var a = first.ServiceProvider.GetRequiredService<IEntitlementQuery>();
        Assert.Same(a, first.ServiceProvider.GetRequiredService<IEntitlementQuery>());
        Assert.NotSame(a, second.ServiceProvider.GetRequiredService<IEntitlementQuery>());
    }

    [Fact]
    public async Task T_07_the_production_api_host_resolves_exactly_one_scoped_fail_closed_default()
    {
        await using var factory = new WebApplicationFactory<ApiEntryPoint>();
        AssertSingleScopedDefault(factory.Services);
    }

    [Fact]
    public void T_07_the_production_worker_host_resolves_exactly_one_scoped_fail_closed_default()
    {
        using var host = WorkerHost.CreateBuilder(["--environment", Environments.Development]).Build();
        AssertSingleScopedDefault(host.Services);
    }
}
