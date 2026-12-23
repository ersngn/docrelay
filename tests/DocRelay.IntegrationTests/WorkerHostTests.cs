using DocRelay.Automation.Infrastructure.Delivery;
using DocRelay.Automation.Infrastructure.Protection;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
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

    /// <summary>T24 (N01 design §10, ADR-016 §8 Amendment A2): a declared job type without a handler stops the start, before any loop
    /// runs; complete registrations start, also while the email lane's own gate is closed (its switch is off by default).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_worker_refuses_to_start_with_an_incomplete_job_type(bool complete)
    {
        var builder = WorkerHost.CreateBuilder(DevelopmentArgs);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.Services.AddModuleJobType(Messaging.ProbeJobs.Note);
        if (complete)
        {
            builder.Services.AddDatabaseJob<UnusedJob>(Messaging.ProbeJobs.Note);
        }

        using var host = builder.Build();
        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        if (complete)
        {
            Assert.Null(error);
            Assert.Equal([JobLane.Email], host.Services.GetRequiredService<JobTypeRegistry>().GatedLanes);
            Assert.Equal("Automation:EmailDelivery:Enabled (off)", host.Services.GetRequiredService<InvitationEmailGate>().ClosedReason());
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            Assert.Contains("probe.note: 0 handlers", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        }
    }

    private sealed class UnusedJob : IDatabaseJobHandler
    {
        public Task<BuildingBlocks.Application.Results.Result<bool>> ApplyAsync(BuildingBlocks.Infrastructure.Messaging.JobRow job, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void Service_graph_validation_is_active_for_the_worker_builder()
    {
        var builder = WorkerHost.CreateBuilder(DevelopmentArgs);
        builder.Services.AddSingleton<NeedsMissingDependency>();

        Assert.Throws<AggregateException>(() => builder.Build());
    }

    /// <summary>
    /// W01 (owner-accepted disposition): the Worker composes the list handlers but holds no API key ring, so its only cursor
    /// protector is the stateless fail-closed one: it issues no cursor and accepts none. The Worker cannot reach the API's
    /// key ring, its Data Protection cursor protector or its authentication at all (no dependency on the Endpoints building
    /// block), and even with an API key directory configured and key generation requested it creates no key there.
    /// </summary>
    [Fact]
    public void The_worker_cursor_protector_refuses_every_cursor_and_the_worker_holds_no_api_key_ring()
    {
        var apiKeys = Directory.CreateTempSubdirectory("docrelay-worker-api-ring-").FullName;
        try
        {
            using var host = WorkerHost.CreateBuilder([.. DevelopmentArgs,
                $"--{DocRelay.BuildingBlocks.Endpoints.Security.ApiDataProtectionOptions.SectionName}:KeyDirectory", apiKeys,
                $"--{DocRelay.BuildingBlocks.Endpoints.Security.ApiDataProtectionOptions.SectionName}:GenerateKeys", "true"]).Build();
            var cursors = Assert.Single(host.Services.GetServices<DocRelay.BuildingBlocks.Application.Pagination.ICursorProtector>());

            Assert.Equal("NoCursorProtector", cursors.GetType().Name);
            Assert.Empty(cursors.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
            Assert.All(cursors.GetType().GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic),
                static c => Assert.Empty(c.GetParameters())); // no key, no data source, no directory access
            var binding = new DocRelay.BuildingBlocks.Application.Pagination.CursorBinding(
                Guid.Empty, DocRelay.BuildingBlocks.Application.Security.ActorAudience.Business, "subject", "workspaces", "none", "name");
            Assert.Throws<InvalidOperationException>(() => cursors.Protect(binding, new(DateTimeOffset.UtcNow, Guid.CreateVersion7())));
            Assert.False(cursors.TryUnprotect("CfDJ8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", binding, out _)); // a Data Protection-shaped token

            Assert.Null(host.Services.GetService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>());
            Assert.DoesNotContain(WorkerAssemblies(), static a => a == "DocRelay.BuildingBlocks.Endpoints" || a.EndsWith(".Endpoints", StringComparison.Ordinal));
            Assert.Empty(Directory.EnumerateFileSystemEntries(apiKeys)); // configuration alone never makes the Worker a key generator
        }
        finally
        {
            Directory.Delete(apiKeys, recursive: true);
        }

        static HashSet<string> WorkerAssemblies()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<System.Reflection.Assembly>([typeof(WorkerHost).Assembly]);
            while (pending.TryPop(out var assembly))
            {
                foreach (var reference in assembly.GetReferencedAssemblies().Where(static r => r.Name!.StartsWith("DocRelay.", StringComparison.Ordinal)))
                {
                    if (seen.Add(reference.Name!))
                    {
                        pending.Push(System.Reflection.Assembly.Load(reference));
                    }
                }
            }

            return seen;
        }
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

    /// <summary>T33, N01 design §4.4: the host itself passes the directories of its other rings, so the notification ring refuses each of them. The Worker knows the API's session ring only when
    /// that setting is present here too.</summary>
    [Theory]
    [InlineData("Identity:OutboundProtection:KeyDirectory")]
    [InlineData("Api:DataProtection:KeyDirectory")]
    public void The_worker_refuses_the_key_directory_of_another_ring_for_notifications(string other)
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-worker-shared-ring-").FullName;
        try
        {
            string? Reason(params string[] settings)
            {
                using var host = WorkerHost.CreateBuilder([.. DevelopmentArgs, "--Automation:NotificationProtection:KeyDirectory", directory, .. settings]).Build();
                return host.Services.GetRequiredService<InvitationPayloadReader>().NotReadyReason();
            }

            Assert.Equal("Automation:NotificationProtection:KeyDirectory (also configured for another key ring)", Reason($"--{other}", directory));
            Assert.Equal("Automation:NotificationProtection:KeyDirectory (no usable key)", Reason()); // the control: alone it is accepted, and empty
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
