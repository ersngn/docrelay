using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Application.Bootstrap;
using DocRelay.Workspaces.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Workspaces;

/// <summary>Owner decisions D-7 and D-8 (design B10): defaults, configuration and the lease bound.</summary>
public sealed class WorkspaceBootstrapOptionsTests
{
    [Fact]
    public void The_approved_defaults_are_a_120_second_lease_a_24_hour_window_and_10_reservations()
    {
        var options = new WorkspaceBootstrapOptions();
        Assert.Equal(TimeSpan.FromSeconds(120), options.LeaseDuration);
        Assert.Equal(TimeSpan.FromHours(24), options.ReplayWindow);
        Assert.Equal(10, options.MaxReservationsPerWindow);
    }

    /// <summary>
    /// B10: the lease covers the tenant plane's worst case from the phase A commit to the end of phase B (the pinned
    /// <c>transaction_timeout</c> plus the worst-case commit wait). The registry primary key stays the final arbiter.
    /// </summary>
    [Fact]
    public void The_lease_covers_the_pinned_tenant_worst_case()
    {
        var limits = DataSourceLimits.Pinned(20);
        Assert.True(new WorkspaceBootstrapOptions().LeaseDuration >= limits.TransactionTimeout + limits.WorstCaseCommitWait,
            $"{limits.TransactionTimeout} + {limits.WorstCaseCommitWait}");
    }

    [Fact]
    public void Configuration_overrides_are_read_and_invalid_values_fail_at_startup()
    {
        var configured = Resolve(new Dictionary<string, string?>
        {
            ["Workspaces:Bootstrap:LeaseDuration"] = "00:03:00",
            ["Workspaces:Bootstrap:MaxReservationsPerWindow"] = "3",
        });
        Assert.Equal(TimeSpan.FromMinutes(3), configured.LeaseDuration);
        Assert.Equal(3, configured.MaxReservationsPerWindow);
        Assert.Equal(TimeSpan.FromHours(24), configured.ReplayWindow);

        Assert.Throws<InvalidOperationException>(() => Resolve(new Dictionary<string, string?> { ["Workspaces:Bootstrap:MaxReservationsPerWindow"] = "0" }));
        Assert.Throws<InvalidOperationException>(() => Resolve(new Dictionary<string, string?> { ["Workspaces:Bootstrap:LeaseDuration"] = "-00:00:01" }));
        Assert.Throws<InvalidOperationException>(() => Resolve(new Dictionary<string, string?> { ["Workspaces:Bootstrap:LeaseDuration"] = "00:00:05" })); // below the approved lease
    }

    private static WorkspaceBootstrapOptions Resolve(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        new WorkspacesModule().AddServices(services, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<WorkspaceBootstrapOptions>();
    }
}
