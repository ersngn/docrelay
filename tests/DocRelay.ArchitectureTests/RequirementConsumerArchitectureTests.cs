using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// T01-T03 TM-54 and TM-65 (T01 design §5.4): the test-only representative consumer is built like a real consumer
/// module. Its compiled DocRelay references are exactly those §5.4 allows, its Endpoints never touch the Templates module,
/// and, with every <c>DocRelay.Tests.RequirementConsumer.&lt;Layer&gt;</c> name mapped to <c>DocRelay.Collections.&lt;Layer&gt;</c>
/// (the first real consumer, K01), the production <see cref="DependencyRules"/> accept every reference, including the
/// framework-package rules. The assemblies are read from their own build output (the solution build produces them); a
/// missing output fails the test.
/// </summary>
public sealed class RequirementConsumerArchitectureTests
{
    private const string Prefix = "DocRelay.Tests.RequirementConsumer.";

    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        // DocRelay.Workspaces.Contracts: IWorkspaceAccessQuery, which the §5.4 authorizer ("active membership of an active
        // workspace, MayWrite") needs. Approved by the owner on 2026-12-12 (T01 design §5.4, T01-T03 evidence §8.22); the
        // approval covers only this Application -> Contracts reference.
        ["Application"] = ["DocRelay.Templates.Contracts", "DocRelay.Workspaces.Contracts", "DocRelay.BuildingBlocks.Application", "DocRelay.SharedKernel"],
        ["Infrastructure"] = [Prefix + "Application", "DocRelay.BuildingBlocks.Infrastructure", "DocRelay.Templates.Contracts", "DocRelay.BuildingBlocks.Application", "DocRelay.SharedKernel"],
        ["Endpoints"] = [Prefix + "Application", "DocRelay.BuildingBlocks.Endpoints", "DocRelay.BuildingBlocks.Application", "DocRelay.SharedKernel"],
    };

    public static TheoryData<string> Layers() => ["Application", "Infrastructure", "Endpoints"];

    [Theory] // TM-54
    [MemberData(nameof(Layers))]
    public void Consumer_assemblies_reference_only_what_the_design_allows(string layer)
    {
        var references = References(layer);
        var docRelay = references.Where(static r => r.StartsWith("DocRelay.", StringComparison.Ordinal)).ToList();
        var unexpected = docRelay.Except(Allowed[layer], StringComparer.Ordinal).ToList();
        Assert.True(unexpected.Count == 0, $"{Prefix}{layer} -> {string.Join(", ", unexpected)}");
        if (layer == "Endpoints")
        {
            Assert.DoesNotContain(docRelay, static r => r.StartsWith("DocRelay.Templates.", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains("DocRelay.Templates.Contracts", docRelay); // the consumer really uses the port
        }
    }

    [Theory] // TM-65
    [MemberData(nameof(Layers))]
    public void Consumer_references_pass_the_production_rules_as_a_collections_module(string layer)
    {
        var source = Map(Prefix + layer);
        Assert.Equal($"DocRelay.Collections.{layer}", source);
        var classified = DependencyRules.Classify(source);
        Assert.Equal(ProjectKind.Module, classified.Kind);
        var violations = new List<string>();
        foreach (var reference in References(layer).Select(Map))
        {
            var innerUsesFramework = (classified.Layer is Layer.Domain or Layer.Contracts or Layer.Application) && DependencyRules.IsFrameworkPackage(reference);
            if (innerUsesFramework || DependencyRules.IsForbiddenPersistenceReference(source, reference) || !DependencyRules.IsCompiledReferenceAllowed(source, reference))
            {
                violations.Add($"{source} -> {reference}");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static string Map(string name) =>
        name.StartsWith(Prefix, StringComparison.Ordinal) ? "DocRelay.Collections." + name[Prefix.Length..] : name;

    private static List<string> References(string layer)
    {
        var name = Prefix + layer;
        var configuration = typeof(RequirementConsumerArchitectureTests).Assembly.GetCustomAttributes<AssemblyConfigurationAttribute>().Single().Configuration;
        var path = Path.Combine(ProjectGraph.FindRepositoryRoot(), "tests", name, "bin", configuration, "net10.0", name + ".dll");
        Assert.True(File.Exists(path), $"the consumer assembly is not built at {path}");
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return [.. metadata.AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name))];
    }
}
