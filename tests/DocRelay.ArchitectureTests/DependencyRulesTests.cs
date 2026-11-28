namespace DocRelay.ArchitectureTests;

/// <summary>Proves the rule engine detects violations, so the repository-wide checks are not vacuous.</summary>
public sealed class DependencyRulesTests
{
    private static ProjectInfo P(string name, string[]? refs = null, string[]? packages = null, string[]? frameworks = null) =>
        new(name, refs ?? [], packages ?? [], frameworks ?? []);

    [Fact]
    public void Allowed_layering_produces_no_violations()
    {
        var projects = new[]
        {
            P(DependencyRules.SharedKernel),
            P(DependencyRules.BuildingBlocksApplication, [DependencyRules.SharedKernel]),
            P(DependencyRules.BuildingBlocksInfrastructure, [DependencyRules.BuildingBlocksApplication], frameworks: ["Microsoft.AspNetCore.App"]),
            P("DocRelay.Collections.Domain", [DependencyRules.SharedKernel]),
            P("DocRelay.Collections.Contracts"),
            P("DocRelay.Collections.Application", ["DocRelay.Collections.Domain", "DocRelay.Collections.Contracts", "DocRelay.Billing.Contracts"]),
            P("DocRelay.Collections.Infrastructure", ["DocRelay.Collections.Application", DependencyRules.BuildingBlocksInfrastructure]),
            P("DocRelay.Collections.Endpoints", ["DocRelay.Collections.Application", "DocRelay.Collections.Contracts"], frameworks: ["Microsoft.AspNetCore.App"]),
            P("DocRelay.Billing.Contracts"),
            P("DocRelay.Api", ["DocRelay.Collections.Infrastructure", "DocRelay.Collections.Endpoints"]),
        };

        Assert.Empty(DependencyRules.FindViolations(projects));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Application", "DocRelay.Documents.Domain")]
    [InlineData("DocRelay.Collections.Application", "DocRelay.Documents.Application")]
    [InlineData("DocRelay.Collections.Infrastructure", "DocRelay.Documents.Infrastructure")]
    [InlineData("DocRelay.Collections.Endpoints", "DocRelay.Documents.Contracts")]
    [InlineData("DocRelay.Collections.Domain", "DocRelay.Collections.Contracts")]
    [InlineData("DocRelay.Collections.Domain", "DocRelay.BuildingBlocks.Application")]
    [InlineData("DocRelay.Collections.Contracts", "DocRelay.Collections.Domain")]
    [InlineData("DocRelay.Collections.Application", "DocRelay.Collections.Infrastructure")]
    [InlineData("DocRelay.Collections.Endpoints", "DocRelay.Collections.Domain")]
    [InlineData("DocRelay.Api", "DocRelay.Collections.Domain")]
    [InlineData("DocRelay.Api", "DocRelay.Worker")]
    [InlineData("DocRelay.SharedKernel", "DocRelay.BuildingBlocks.Application")]
    public void Forbidden_reference_is_reported(string source, string target)
    {
        var violations = DependencyRules.FindViolations([P(source, [target]), P(target)]);

        Assert.Contains(violations, v => v.StartsWith($"{source} -> {target}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Domain", "Microsoft.EntityFrameworkCore")]
    [InlineData("DocRelay.Collections.Contracts", "FluentValidation")]
    [InlineData("DocRelay.SharedKernel", "Newtonsoft.Json")]
    [InlineData("DocRelay.Collections.Application", "Npgsql.EntityFrameworkCore.PostgreSQL")]
    public void Framework_package_in_inner_layer_is_reported(string project, string package)
    {
        var violations = DependencyRules.FindViolations([P(project, packages: [package])]);

        Assert.Contains(violations, v => v.Contains(package, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Domain")]
    [InlineData("DocRelay.Collections.Application")]
    [InlineData("DocRelay.Collections.Contracts")]
    public void AspNetCore_framework_reference_in_inner_layer_is_reported(string project)
    {
        var violations = DependencyRules.FindViolations([P(project, frameworks: ["Microsoft.AspNetCore.App"])]);

        Assert.Single(violations);
    }

    [Fact]
    public void Unknown_project_name_is_reported()
    {
        var violations = DependencyRules.FindViolations([P("DocRelay.Shipping.Domain")]);

        Assert.Single(violations);
    }

    [Fact]
    public void Module_cycle_through_contracts_is_reported()
    {
        var projects = new[]
        {
            P("DocRelay.Collections.Application", ["DocRelay.Billing.Contracts"]),
            P("DocRelay.Billing.Application", ["DocRelay.Collections.Contracts"]),
            P("DocRelay.Billing.Contracts"),
            P("DocRelay.Collections.Contracts"),
        };

        var cycles = DependencyRules.FindModuleCycles(projects).ToList();

        Assert.Single(cycles);
        Assert.Contains("Billing", cycles[0], StringComparison.Ordinal);
        Assert.Contains("Collections", cycles[0], StringComparison.Ordinal);
    }
}
