namespace DocRelay.ArchitectureTests;

/// <summary>Proves the rule engine detects violations, so the repository-wide checks are not vacuous.</summary>
public sealed class DependencyRulesTests
{
    private static ProjectInfo P(string name, string[]? refs = null, string[]? packages = null, string[]? frameworks = null,
        string[]? assemblies = null) =>
        new(name, refs ?? [], packages ?? [], frameworks ?? [], assemblies ?? []);

    [Fact]
    public void Allowed_layering_produces_no_violations()
    {
        var projects = new[]
        {
            P(DependencyRules.SharedKernel),
            P(DependencyRules.BuildingBlocksApplication, [DependencyRules.SharedKernel]),
            P(DependencyRules.BuildingBlocksInfrastructure, [DependencyRules.BuildingBlocksApplication]),
            P(DependencyRules.BuildingBlocksEndpoints, [DependencyRules.BuildingBlocksApplication], frameworks: ["Microsoft.AspNetCore.App"]),
            P("DocRelay.Collections.Domain", [DependencyRules.SharedKernel]),
            P("DocRelay.Collections.Contracts"),
            P("DocRelay.Collections.Application", ["DocRelay.Collections.Domain", "DocRelay.Collections.Contracts", "DocRelay.Billing.Contracts"]),
            P("DocRelay.Collections.Infrastructure", ["DocRelay.Collections.Application", DependencyRules.BuildingBlocksInfrastructure]),
            P("DocRelay.Collections.Endpoints", ["DocRelay.Collections.Application", "DocRelay.Collections.Contracts", DependencyRules.BuildingBlocksEndpoints],
                frameworks: ["Microsoft.AspNetCore.App"]),
            P("DocRelay.Billing.Contracts"),
            P("DocRelay.Api", ["DocRelay.Collections.Infrastructure", "DocRelay.Collections.Endpoints", DependencyRules.BuildingBlocksEndpoints]),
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
    [InlineData("DocRelay.Collections.Endpoints", "DocRelay.BuildingBlocks.Infrastructure")]
    [InlineData("DocRelay.Collections.Infrastructure", "DocRelay.BuildingBlocks.Endpoints")]
    [InlineData("DocRelay.Collections.Application", "DocRelay.BuildingBlocks.Endpoints")]
    [InlineData("DocRelay.BuildingBlocks.Infrastructure", "DocRelay.BuildingBlocks.Endpoints")]
    [InlineData("DocRelay.BuildingBlocks.Endpoints", "DocRelay.BuildingBlocks.Infrastructure")]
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
    [InlineData("DocRelay.Collections.Application", "npgsql")] // NuGet IDs are case-insensitive
    [InlineData("DocRelay.BuildingBlocks.Application", "microsoft.entityframeworkcore")]
    public void Framework_package_in_inner_layer_is_reported(string project, string package)
    {
        var violations = DependencyRules.FindViolations([P(project, packages: [package])]);

        Assert.Contains(violations, v => v.Contains(package, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Application")]
    [InlineData("DocRelay.Collections.Endpoints")]
    [InlineData("DocRelay.BuildingBlocks.Application")]
    [InlineData("DocRelay.BuildingBlocks.Endpoints")]
    [InlineData("DocRelay.SharedKernel")]
    public void FluentValidation_outside_infrastructure_is_reported(string project)
    {
        var violations = DependencyRules.FindViolations([P(project, packages: ["fluentvalidation"])]);

        Assert.Contains(violations, v => v.Contains("fluentvalidation", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Infrastructure")]
    [InlineData("DocRelay.BuildingBlocks.Infrastructure")]
    public void FluentValidation_in_infrastructure_is_allowed(string project)
    {
        Assert.Empty(DependencyRules.FindViolations([P(project, packages: ["FluentValidation"])]));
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

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Npgsql")]
    [InlineData("npgsql.entityframeworkcore.postgresql")]
    public void Persistence_package_in_endpoints_is_reported(string package)
    {
        var violations = DependencyRules.FindViolations([P("DocRelay.Collections.Endpoints", packages: [package])]);

        Assert.Contains(violations, v => v.Contains(package, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Endpoints", "Microsoft.EntityFrameworkCore", true)]
    [InlineData("DocRelay.Collections.Endpoints", "Npgsql", true)]
    [InlineData("DocRelay.Collections.Endpoints", "Microsoft.AspNetCore.Http.Abstractions", false)]
    [InlineData("DocRelay.Collections.Infrastructure", "Npgsql", false)]
    public void Persistence_assemblies_are_forbidden_only_in_endpoints(string source, string assembly, bool forbidden)
    {
        Assert.Equal(forbidden, DependencyRules.IsForbiddenPersistenceReference(source, assembly));
    }

    [Fact]
    public void Migrator_is_an_approved_host_that_may_compose_module_infrastructure()
    {
        Assert.Equal(ProjectKind.Host, DependencyRules.Classify("DocRelay.Migrator").Kind);
        Assert.Empty(DependencyRules.FindViolations([P("DocRelay.Migrator", ["DocRelay.Collections.Infrastructure"]), P("DocRelay.Collections.Infrastructure")]));
        Assert.NotEmpty(DependencyRules.FindViolations([P("DocRelay.Api", ["DocRelay.Migrator"]), P("DocRelay.Migrator")]));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Domain")]
    [InlineData("DocRelay.Collections.Contracts")]
    [InlineData("DocRelay.Collections.Application")]
    public void Raw_assembly_reference_in_inner_layer_is_reported(string project)
    {
        var violations = DependencyRules.FindViolations([P(project, assemblies: ["Some.Vendor.Sdk"])]);

        Assert.Contains(violations, v => v.Contains("Some.Vendor.Sdk", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DocRelay.Collections.Endpoints", "DocRelay.Collections.Domain", false)]
    [InlineData("DocRelay.Collections.Application", "DocRelay.Collections.Infrastructure", false)]
    [InlineData("DocRelay.Collections.Infrastructure", "DocRelay.Documents.Domain", false)]
    [InlineData("DocRelay.Collections.Endpoints", "DocRelay.Collections.Application", true)]
    [InlineData("DocRelay.Collections.Application", "DocRelay.Billing.Contracts", true)]
    [InlineData("DocRelay.Collections.Application", "System.Runtime", true)] // non-DocRelay assemblies are judged by package rules
    public void Compiled_reference_check_applies_layer_rules_within_a_module(string source, string target, bool allowed)
    {
        Assert.Equal(allowed, DependencyRules.IsCompiledReferenceAllowed(source, target));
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
