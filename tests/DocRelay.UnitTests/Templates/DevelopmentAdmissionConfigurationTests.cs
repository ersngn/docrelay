using System.Xml.Linq;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Application.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Admission;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Templates.Application.Templates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Templates;

/// <summary>
/// T02-T01 closeout (owner directive 2026-12-16): the approved development configuration is option 2 with a 1.5 GiB
/// (1 536 MiB) API reference container, committed only as the Development environment's settings. The shipped (production)
/// configuration keeps no Templates admission pool, so its Templates routes fail closed. The host is composed from the API
/// project's own content root (no database is contacted: data sources connect lazily).
/// </summary>
public sealed class DevelopmentAdmissionConfigurationTests
{
    private const long MiB = 1024 * 1024;

    private static readonly string ApiContentRoot = Path.Combine(FindRoot(), "src", "Hosts", "DocRelay.Api");

    private static WebApplication Build(string environment)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environment,
            ContentRootPath = ApiContentRoot,
            ApplicationName = typeof(ApiEntryPoint).Assembly.GetName().Name,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = "Host=127.0.0.1;Database=composition;Username=docrelay_app",
        });
        ApiHost.ConfigureServices(builder);
        return builder.Build();
    }

    /// <summary>H at a container limit: the runtime's default GC hard limit, 75 % of the limit (design R3).</summary>
    private static long HeapAt(long containerBytes) => containerBytes * 3 / 4;

    [Fact]
    public async Task Development_configuration_is_option_2_exactly()
    {
        await using var app = Build("Development");

        var templates = app.Services.GetRequiredService<TemplateAdmissionOptions>();
        Assert.Equal(10, templates.WriteK);
        Assert.Equal(5, templates.ReadK);
        Assert.Equal(1 * MiB, templates.WriteC);
        Assert.Equal(1 * MiB, templates.ReadC);
        Assert.Equal(80 * MiB, templates.MaxReservationBytes);
        Assert.Equal(11_534_336, templates.MaxVersionBytes);
        Assert.Equal(TimeSpan.FromSeconds(120), templates.PreHeaderDeadline);
        Assert.Equal(TimeSpan.FromSeconds(300), templates.ResponseDeadlineMax);
        Assert.Equal(80 * MiB, templates.LargestReservationBytes); // R_top: R(C-9) and R(S_max) are capped at R_max

        // Resolving the options runs the host's startup feasibility validation (FEAS-1, -2, -4, -7, -8, C1–C4).
        var admission = app.Services.GetRequiredService<IOptions<AdmissionOptions>>().Value;
        var pool = admission.Pools[TemplateAdmissionOptions.Pool];
        Assert.Equal(480 * MiB, pool.BudgetBytes);
        Assert.Equal(80 * MiB, pool.LargestReservationBytes);
        Assert.Equal(96 * MiB, pool.PrincipalBytes);
        Assert.Equal(96 * MiB, pool.PrincipalUnattributedBytes);
        Assert.Equal(192 * MiB, pool.WorkspaceBytes);
        Assert.Equal(192 * MiB, pool.UnattributedBytes);
        Assert.Equal(96 * MiB, admission.BaselineHeapBytes);
        Assert.Equal(0.25, admission.HeadroomShare);
        Assert.Single(admission.Pools);

        // Statement timeout 15 s: the pinned development and test default, unchanged.
        Assert.Equal(TimeSpan.FromSeconds(15), DataSourceLimits.Pinned(1).StatementTimeout);
    }

    [Fact]
    public async Task Development_configuration_starts_in_the_1_5_GiB_reference_container_and_refuses_one_too_small()
    {
        await using var app = Build("Development");
        var admission = app.Services.GetRequiredService<IOptions<AdmissionOptions>>().Value;
        var demands = app.Services.GetServices<AdmissionPoolDemand>().ToList();
        Assert.Contains(demands, d => d.Pool == TemplateAdmissionOptions.Pool);

        // FEAS-4 at 1 536 MiB: 480 MiB <= (1 152 - 96) x 0.75 = 792 MiB.
        var reference = new AdmissionOptionsValidator(demands, () => HeapAt(1536 * MiB)).Validate(null, admission);
        Assert.True(reference.Succeeded, string.Join("; ", reference.Failures ?? []));

        // Fail closed: at 512 MiB (H 384 MiB) the same configuration does not start.
        var small = new AdmissionOptionsValidator(demands, () => HeapAt(512 * MiB)).Validate(null, admission);
        Assert.True(small.Failed);
        Assert.Contains(small.Failures!, f => f.Contains("FEAS-4", StringComparison.Ordinal));
    }

    [Fact]
    public void Development_file_holds_exactly_the_approved_keys_and_nothing_else()
    {
        // "Everything else unchanged": any further key (slots, queues, lookup bounds, K, rates) fails here, so every other
        // setting keeps its class default.
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Admission:BaselineHeapBytes"] = "100663296",
            ["Admission:HeadroomShare"] = "0.25",
            ["Admission:Pools:templates:BudgetBytes"] = "503316480",
            ["Admission:Pools:templates:LargestReservationBytes"] = "83886080",
            ["Admission:Pools:templates:PrincipalBytes"] = "100663296",
            ["Admission:Pools:templates:PrincipalUnattributedBytes"] = "100663296",
            ["Admission:Pools:templates:WorkspaceBytes"] = "201326592",
            ["Admission:Pools:templates:UnattributedBytes"] = "201326592",
            ["Templates:Admission:WriteK"] = "10",
            ["Templates:Admission:WriteC"] = "1048576",
            ["Templates:Admission:ReadK"] = "5",
            ["Templates:Admission:ReadC"] = "1048576",
            ["Templates:Admission:MaxReservationBytes"] = "83886080",
            ["Templates:Admission:MaxVersionBytes"] = "11534336",
            ["Templates:Admission:PreHeaderDeadline"] = "00:02:00",
            ["Templates:Admission:ResponseDeadlineMax"] = "00:05:00",
        };
        var file = new ConfigurationBuilder().AddJsonFile(Path.Combine(ApiContentRoot, "appsettings.Development.json")).Build();
        var actual = file.AsEnumerable().Where(static e => e.Value is not null).ToDictionary(static e => e.Key, static e => e.Value!, StringComparer.Ordinal);
        Assert.Equal(expected.OrderBy(static e => e.Key, StringComparer.Ordinal), actual.OrderBy(static e => e.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void Development_file_is_never_published()
    {
        // Second safeguard next to the environment name: a published host never contains the development configuration.
        var project = XDocument.Load(Path.Combine(ApiContentRoot, "DocRelay.Api.csproj"));
        Assert.Contains(project.Descendants("Content"), static c =>
            (string?)c.Attribute("Update") == "appsettings.Development.json" && (string?)c.Attribute("CopyToPublishDirectory") == "Never");
    }

    [Fact]
    public async Task Shipped_configuration_has_no_admission_pool_so_Templates_fail_closed()
    {
        await using var app = Build("Production");

        Assert.Empty(app.Services.GetRequiredService<IOptions<AdmissionOptions>>().Value.Pools);
        var shipped = new ConfigurationBuilder().AddJsonFile(Path.Combine(ApiContentRoot, "appsettings.json")).Build();
        Assert.False(shipped.GetSection(AdmissionOptions.Section).Exists());
        Assert.False(shipped.GetSection(TemplateAdmissionOptions.Section).Exists());
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DocRelay.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
