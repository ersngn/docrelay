using DocRelay.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DocRelay.IntegrationTests;

public sealed class WorkerHostTests
{
    // HostApplicationBuilder decides ValidateOnBuild/ValidateScopes in its constructor, so the
    // environment must come in through host arguments, not be changed after creation.
    private static readonly string[] DevelopmentArgs = ["--environment", Environments.Development];

    [Fact]
    public async Task Worker_host_builds_with_validated_service_graph_and_stops_cleanly()
    {
        var builder = WorkerHost.CreateBuilder(DevelopmentArgs);
        Assert.True(builder.Environment.IsDevelopment());
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Service_graph_validation_is_active_for_the_worker_builder()
    {
        var builder = WorkerHost.CreateBuilder(DevelopmentArgs);
        builder.Services.AddSingleton<NeedsMissingDependency>();

        Assert.Throws<AggregateException>(() => builder.Build());
    }

    private sealed class MissingDependency;

    private sealed class NeedsMissingDependency(MissingDependency dependency)
    {
        public MissingDependency Dependency { get; } = dependency;
    }
}
