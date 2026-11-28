using DocRelay.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests;

public sealed class WorkerHostTests
{
    [Fact]
    public async Task Worker_host_builds_with_validated_service_graph_and_stops_cleanly()
    {
        var builder = WorkerHost.CreateBuilder([]);
        builder.Environment.EnvironmentName = Environments.Development; // enables ValidateOnBuild/ValidateScopes
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
