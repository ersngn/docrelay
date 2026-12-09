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

    /// <summary>
    /// W01: the Worker composes the list handlers but holds no API key ring, so its cursor protector issues and accepts
    /// no cursor (never the API's Data Protection implementation).
    /// </summary>
    [Fact]
    public void The_worker_cursor_protector_refuses_every_cursor()
    {
        using var host = WorkerHost.CreateBuilder(DevelopmentArgs).Build();
        var cursors = host.Services.GetRequiredService<DocRelay.BuildingBlocks.Application.Pagination.ICursorProtector>();

        Assert.Equal("NoCursorProtector", cursors.GetType().Name);
        var binding = new DocRelay.BuildingBlocks.Application.Pagination.CursorBinding(
            Guid.Empty, DocRelay.BuildingBlocks.Application.Security.ActorAudience.Business, "subject", "workspaces", "none", "name");
        Assert.Throws<InvalidOperationException>(() => cursors.Protect(binding, new(DateTimeOffset.UtcNow, Guid.CreateVersion7())));
        Assert.False(cursors.TryUnprotect("anything", binding, out _));
    }

    /// <summary>
    /// D3 (I01-T04): the Worker never creates outbound-payload keys. Its only <c>OutboundMessageProtector</c> is the
    /// relay-mode one, so even a Worker component that tried to protect a payload on an empty ring creates nothing.
    /// </summary>
    [Fact]
    public void The_worker_resolves_only_a_protector_that_never_creates_keys()
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-worker-ring-").FullName;
        try
        {
            var builder = WorkerHost.CreateBuilder([.. DevelopmentArgs, "--Identity:OutboundProtection:KeyDirectory", directory]);
            using var host = builder.Build();

            var protector = host.Services.GetRequiredService<DocRelay.Identity.Infrastructure.Outbound.OutboundMessageProtector>();
            Assert.False(protector.CheckReadyNow());
            Assert.Throws<InvalidOperationException>(() => protector.Protect(
                new DocRelay.Identity.Infrastructure.Outbound.OutboundBinding(Guid.CreateVersion7(), "email_verification", "a@example.test", "en",
                    DateTimeOffset.UtcNow.AddDays(1)),
                new DocRelay.Identity.Infrastructure.Outbound.OutboundPayload(new string('A', 64), Guid.NewGuid())));
            Assert.Same(protector, host.Services.GetRequiredService<DocRelay.Identity.Infrastructure.Outbound.OutboundMessageProtector>());
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class MissingDependency;

    private sealed class NeedsMissingDependency(MissingDependency dependency)
    {
        public MissingDependency Dependency { get; } = dependency;
    }
}
