using System.Text.RegularExpressions;
using DocRelay.Api;
using DocRelay.BuildingBlocks.Endpoints;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Api;

/// <summary>
/// Contract-first check (ADR-014 §5, API Specification §8): every <c>/api/v1</c> operation the production
/// API host maps must exist in <c>docs/api/openapi.yaml</c> with the same method and path template.
/// Breaking changes to the document itself are caught by oasdiff in CI.
/// </summary>
public sealed partial class OpenApiRouteContractTests(WebApplicationFactory<ApiEntryPoint> factory)
    : IClassFixture<WebApplicationFactory<ApiEntryPoint>>
{
    private static readonly string[] HttpMethods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

    [Fact]
    public void Contract_parser_reads_every_documented_operation()
    {
        var operations = ContractOperations();

        // API Specification header: 181 operations (179 + getSignInState, I02, ADR-015 A8.6; + getMfaStatus, I04, CR-I04-01).
        // Guards the parser against silently reading nothing.
        Assert.Equal(181, operations.Count);
        Assert.Contains("GET /auth/csrf", operations);
    }

    [Fact]
    public void Every_runtime_api_operation_is_in_the_contract()
    {
        var runtime = RuntimeOperations(factory.Services.GetRequiredService<EndpointDataSource>());

        var undocumented = runtime.Except(ContractOperations()).Order(StringComparer.Ordinal).ToList();

        Assert.True(undocumented.Count == 0, "Mapped but not in openapi.yaml: " + string.Join(", ", undocumented));
    }

    [Fact]
    public async Task Checker_detects_an_undocumented_route()
    {
        await using var host = await TestApiHost.StartAsync();

        var runtime = RuntimeOperations(host.Services.GetRequiredService<EndpointDataSource>());

        Assert.Contains("GET /probe/me", runtime.Except(ContractOperations()));
    }

    internal static HashSet<string> RuntimeOperations(EndpointDataSource source) =>
        source.Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith(ApiPipeline.BasePath + "/", StringComparison.Ordinal) == true)
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                .Select(m => $"{m.ToUpperInvariant()} {NormalizeTemplate(e.RoutePattern.RawText![ApiPipeline.BasePath.Length..])}"))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// AR-1 (I04 design §5.10, G-12): every mapped operation the contract flags <c>x-step-up-required: true</c> with
    /// <c>x-surface: business</c> carries <c>RequireStepUp</c> metadata, and only those do. Platform operations use
    /// <c>stepUpPlatform</c> and never a business grant.
    /// </summary>
    [Fact]
    public void AR_1_every_mapped_business_step_up_operation_requires_a_grant_and_only_those()
    {
        var source = factory.Services.GetRequiredService<EndpointDataSource>();
        var runtime = RuntimeOperations(source);
        var flagged = StepUpOperations();
        var withMetadata = source.Endpoints.OfType<RouteEndpoint>()
            .Where(static e => e.Metadata.GetMetadata<DocRelay.Identity.Endpoints.Sessions.StepUpRequirement>() is not null)
            .SelectMany(static e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                .Select(m => $"{m.ToUpperInvariant()} {NormalizeTemplate(e.RoutePattern.RawText![ApiPipeline.BasePath.Length..])}"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(["POST /me/mfa/disable", "POST /me/mfa/setup"], runtime.Intersect(flagged).Order(StringComparer.Ordinal));
        Assert.Equal(runtime.Intersect(flagged).Order(StringComparer.Ordinal), withMetadata.Order(StringComparer.Ordinal));
        Assert.Contains("POST /workspaces/{workspaceId}/owner-transfer", flagged); // a later business consumer (SU-OB)
        Assert.DoesNotContain("POST /platform/jobs/{jobId}/retry", flagged); // platform: x-surface is not business
    }

    /// <summary>The contract's business operations flagged <c>x-step-up-required: true</c>.</summary>
    internal static HashSet<string> StepUpOperations()
    {
        var lines = File.ReadAllLines(Path.Combine(RepositoryRoot(), "docs/api/openapi.yaml"));
        var flagged = new HashSet<string>(StringComparer.Ordinal);
        string? path = null, operation = null;
        bool stepUp = false, business = false;
        void Close()
        {
            if (operation is not null && stepUp && business)
            {
                flagged.Add(operation);
            }

            (operation, stepUp, business) = (null, false, false);
        }

        foreach (var line in lines)
        {
            if (PathLine().Match(line) is { Success: true } p)
            {
                Close();
                path = p.Groups[1].Value.Trim('\'', '"');
            }
            else if (path is not null && MethodLine().Match(line) is { Success: true } m && HttpMethods.Contains(m.Groups[1].Value))
            {
                Close();
                operation = $"{m.Groups[1].Value.ToUpperInvariant()} {path}";
            }
            else if (operation is not null && line.Trim() == "x-step-up-required: true")
            {
                stepUp = true;
            }
            else if (operation is not null && line.Trim() == "x-surface: business")
            {
                business = true;
            }
            else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                Close();
                path = null;
            }
        }

        Close();
        return flagged;
    }

    /// <summary>
    /// U01 CT-1 (CR-U01-01): the module owning every operation is the same in <c>openapi.yaml</c> (<c>x-module</c>) and in
    /// <c>endpoint_catalog.csv</c>, so a move such as <c>listActivity</c> Audit → Workspaces (OD-U01-8) cannot be half applied.
    /// </summary>
    [Fact]
    public void Every_operation_module_matches_the_endpoint_catalog()
    {
        var contract = new Dictionary<string, string>(StringComparer.Ordinal);
        string? path = null, method = null;
        var inPaths = false;
        foreach (var line in File.ReadAllLines(Path.Combine(RepositoryRoot(), "docs/api/openapi.yaml")))
        {
            if (line == "paths:")
            {
                inPaths = true;
                continue;
            }

            if (!inPaths || (line.Length > 0 && !char.IsWhiteSpace(line[0])))
            {
                if (inPaths)
                {
                    break;
                }

                continue;
            }

            if (PathLine().Match(line) is { Success: true } p)
            {
                (path, method) = (p.Groups[1].Value.Trim('\'', '"'), null);
            }
            else if (path is not null && MethodLine().Match(line) is { Success: true } m && HttpMethods.Contains(m.Groups[1].Value))
            {
                method = m.Groups[1].Value.ToUpperInvariant();
            }
            else if (method is not null && line.StartsWith("      x-module: ", StringComparison.Ordinal))
            {
                contract[$"{method} {path}"] = line["      x-module: ".Length..].Trim();
            }
        }

        using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(Path.Combine(RepositoryRoot(), "docs/api/endpoint_catalog.csv"));
        parser.SetDelimiters(",");
        parser.HasFieldsEnclosedInQuotes = true;
        var header = parser.ReadFields()!.Select(static h => h.TrimStart('\uFEFF')).ToList();
        var catalog = new Dictionary<string, string>(StringComparer.Ordinal);
        while (parser.ReadFields() is { } row)
        {
            catalog[$"{row[header.IndexOf("method")]} {row[header.IndexOf("path")]}"] = row[header.IndexOf("module")];
        }

        Assert.Equal(ContractOperations().Count, contract.Count); // every operation declares its module
        Assert.Equal(contract.OrderBy(static e => e.Key, StringComparer.Ordinal), catalog.OrderBy(static e => e.Key, StringComparer.Ordinal));
        Assert.Equal("Workspaces", contract["GET /workspaces/{workspaceId}/activity"]);
    }

    internal static HashSet<string> ContractOperations()
    {
        var lines = File.ReadAllLines(Path.Combine(RepositoryRoot(), "docs/api/openapi.yaml"));
        var operations = new HashSet<string>(StringComparer.Ordinal);
        var inPaths = false;
        string? path = null;
        foreach (var line in lines)
        {
            if (line == "paths:")
            {
                inPaths = true;
                continue;
            }

            if (inPaths && line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                break; // next top-level key
            }

            if (!inPaths)
            {
                continue;
            }

            if (PathLine().Match(line) is { Success: true } p)
            {
                path = p.Groups[1].Value.Trim('\'', '"');
            }
            else if (path is not null && MethodLine().Match(line) is { Success: true } m && HttpMethods.Contains(m.Groups[1].Value))
            {
                operations.Add($"{m.Groups[1].Value.ToUpperInvariant()} {path}");
            }
        }

        return operations;
    }

    // "{workspaceId:guid}" → "{workspaceId}", "{**rest}" → "{rest}", trailing slash removed.
    private static string NormalizeTemplate(string template) =>
        RouteParameter().Replace(template.TrimEnd('/'), static m => "{" + m.Groups[1].Value + "}") is { Length: > 0 } t ? t : "/";

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [GeneratedRegex(@"^  (['""]?/[^:]*['""]?):\s*$")]
    private static partial Regex PathLine();

    [GeneratedRegex(@"^    ([a-z]+):\s*$")]
    private static partial Regex MethodLine();

    [GeneratedRegex(@"\{\*{0,2}([A-Za-z0-9_]+)(?::[^}]*)?\??\}")]
    private static partial Regex RouteParameter();
}
