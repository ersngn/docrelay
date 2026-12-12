using System.Reflection;
using System.Text.Json;
using DocRelay.Api;
using DocRelay.IntegrationTests.Api;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using DocRelay.Tests.RequirementConsumer.Application;
using DocRelay.Tests.RequirementConsumer.Endpoints;
using DocRelay.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>
/// T01-T03 TM-45 (T01 design §5.4): the representative consumer and its probe route are test-only. The production API
/// host — the real entry point and module catalog, without any test host additions — maps no probe route and
/// registers no consumer service, and no production host (API, Worker, Migrator) depends on a test consumer project,
/// either in its compiled references or in its build output's dependency manifest. The control proves the same check
/// finds the probe as soon as a host registers it.
/// </summary>
public sealed class RequirementFieldProbeIsolationTests(WebApplicationFactory<ApiEntryPoint> factory)
    : IClassFixture<WebApplicationFactory<ApiEntryPoint>>
{
    private const string ProbeRoute = "/api/v1/probe/workspaces/{workspaceId:guid}/requirement-fields";

    [Fact] // TM-45
    public void The_production_api_maps_no_probe_route_and_registers_no_consumer_service()
    {
        var routes = Routes(factory.Services.GetRequiredService<EndpointDataSource>());
        Assert.Contains("/api/v1/auth/csrf", routes); // guards against reading an empty or different table
        Assert.DoesNotContain(ProbeRoute, routes);
        Assert.DoesNotContain(routes, static r => r.Contains("/probe", StringComparison.OrdinalIgnoreCase) || r.Contains("requirement-fields", StringComparison.Ordinal));

        Assert.Null(factory.Services.GetService<ProbeObservations>());
        Assert.Null(factory.Services.GetService<ProbeCodecWitness>());
        Assert.Null(factory.Services.GetService<ProbeBodyGate>());
        Assert.DoesNotContain(ApiModuleCatalog.Endpoints, static m => IsTestConsumer(m.GetType().Assembly.GetName().Name));
        Assert.DoesNotContain(ApiModuleCatalog.Modules, static m => IsTestConsumer(m.GetType().Assembly.GetName().Name));
    }

    [Fact] // TM-45 control: the same check finds the probe when a host registers it
    public async Task The_check_finds_the_probe_route_in_a_host_that_registers_it()
    {
        await using var host = await TestApiHost.StartAsync();

        var routes = Routes(host.Services.GetRequiredService<EndpointDataSource>());

        Assert.Contains(ProbeRoute, routes);
        Assert.NotNull(host.Services.GetService<ProbeObservations>());
    }

    [Fact] // TM-45: no production host depends on a test consumer project
    public void No_production_host_references_or_ships_a_test_consumer_project()
    {
        foreach (var entry in new[] { typeof(ApiEntryPoint).Assembly, typeof(WorkerHost).Assembly, typeof(DocRelay.Migrator.MigrationRunner).Assembly })
        {
            var closure = DocRelayClosure(entry);
            Assert.True(closure.Count > 5, $"{entry.GetName().Name}: {closure.Count} DocRelay assemblies");
            Assert.DoesNotContain(closure, IsTestConsumer);

            var name = entry.GetName().Name!;
            var manifest = Path.Combine(RepositoryRoot(), "src", "Hosts", name, "bin", Configuration(), "net10.0", $"{name}.deps.json");
            Assert.True(File.Exists(manifest), $"the host is not built at {manifest}");
            using var deps = JsonDocument.Parse(File.ReadAllText(manifest));
            var libraries = deps.RootElement.GetProperty("libraries").EnumerateObject().Select(static l => l.Name).ToList();
            Assert.Contains(libraries, static l => l.StartsWith("DocRelay.Templates.Infrastructure/", StringComparison.Ordinal));
            Assert.DoesNotContain(libraries, static l => l.StartsWith("DocRelay.Tests.", StringComparison.Ordinal));
        }
    }

    [Fact] // TM-53 (production composition): API and Worker each register one IRequirementFieldCodec, as a singleton
    public void The_production_api_and_worker_register_one_singleton_codec()
    {
        var captured = new List<ServiceDescriptor>();
        using var api = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => captured.AddRange(s))); // observes only
        var apiCodec = api.Services.GetRequiredService<IRequirementFieldCodec>();
        var apiDescriptor = Assert.Single(captured, static d => d.ServiceType == typeof(IRequirementFieldCodec));
        Assert.Equal(ServiceLifetime.Singleton, apiDescriptor.Lifetime);
        Assert.IsType<RequirementFieldCodec>(apiCodec);
        using (var scope = api.Services.CreateScope())
        {
            Assert.Same(apiCodec, scope.ServiceProvider.GetRequiredService<IRequirementFieldCodec>());
        }

        var worker = WorkerHost.CreateBuilder([]);
        var workerDescriptor = Assert.Single(worker.Services, static d => d.ServiceType == typeof(IRequirementFieldCodec));
        Assert.Equal(ServiceLifetime.Singleton, workerDescriptor.Lifetime);
        using var provider = worker.Services.BuildServiceProvider();
        var workerCodec = provider.GetRequiredService<IRequirementFieldCodec>();
        Assert.IsType<RequirementFieldCodec>(workerCodec);
        using var workerScope = provider.CreateScope();
        Assert.Same(workerCodec, workerScope.ServiceProvider.GetRequiredService<IRequirementFieldCodec>());
    }

    internal static bool IsTestConsumer(string? assembly) => assembly?.StartsWith("DocRelay.Tests.", StringComparison.Ordinal) == true;

    private static List<string> Routes(EndpointDataSource source) =>
        [.. source.Endpoints.OfType<RouteEndpoint>().Select(static e => e.RoutePattern.RawText ?? "")];

    private static HashSet<string> DocRelayClosure(Assembly entry)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { entry.GetName().Name! };
        var queue = new Queue<Assembly>([entry]);
        while (queue.Count > 0)
        {
            foreach (var reference in queue.Dequeue().GetReferencedAssemblies())
            {
                if (reference.Name?.StartsWith("DocRelay.", StringComparison.Ordinal) == true && seen.Add(reference.Name))
                {
                    queue.Enqueue(Assembly.Load(reference));
                }
            }
        }

        return seen;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DocRelay.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    private static string Configuration() => typeof(RequirementFieldProbeIsolationTests).Assembly
        .GetCustomAttributes<AssemblyConfigurationAttribute>().Single().Configuration;
}
