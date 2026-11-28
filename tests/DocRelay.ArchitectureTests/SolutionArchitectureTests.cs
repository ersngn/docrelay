using System.Reflection;
using System.Xml.Linq;

namespace DocRelay.ArchitectureTests;

/// <summary>F01 criterion: modules communicate only through permitted Contracts references.</summary>
public sealed class SolutionArchitectureTests
{
    private static readonly Layer[] AllLayers = Enum.GetValues<Layer>();
    private readonly string _root = ProjectGraph.FindRepositoryRoot();

    [Fact]
    public void Source_projects_follow_module_dependency_rules()
    {
        var violations = DependencyRules.FindViolations(ProjectGraph.LoadSourceProjects(_root));

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Every_approved_module_has_all_layers()
    {
        var names = ProjectGraph.LoadSourceProjects(_root).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var missing = DependencyRules.Modules
            .SelectMany(module => AllLayers.Select(layer => $"DocRelay.{module}.{layer}"))
            .Where(expected => !names.Contains(expected))
            .ToList();

        Assert.True(missing.Count == 0, "Missing module projects: " + string.Join(", ", missing));
    }

    [Fact]
    public void Solution_includes_every_source_and_test_project()
    {
        var solution = XDocument.Load(Path.Combine(_root, "DocRelay.slnx"));
        var inSolution = solution.Descendants("Project")
            .Select(e => ((string?)e.Attribute("Path") ?? string.Empty).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        var onDisk = new[] { "src", "tests" }
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(_root, dir), "*.csproj", SearchOption.AllDirectories))
            .Select(path => Path.GetRelativePath(_root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            .ToList();

        var missing = onDisk.Where(path => !inSolution.Contains(path)).ToList();
        Assert.True(missing.Count == 0, "Projects not in DocRelay.slnx (CI would skip them): " + string.Join(", ", missing));
    }

    /// <summary>
    /// Second line of defence on compiled output: catches transitive or package-introduced
    /// references that a csproj-only check could miss.
    /// </summary>
    [Fact]
    public void Compiled_module_assemblies_respect_layering()
    {
        var assemblies = LoadDocRelayAssemblies();
        Assert.Contains(assemblies, a => a.GetName().Name == "DocRelay.Collections.Domain");

        var violations = new List<string>();
        foreach (var assembly in assemblies)
        {
            var source = DependencyRules.Classify(assembly.GetName().Name!);
            if (source.Kind != ProjectKind.Module)
            {
                continue;
            }

            foreach (var reference in assembly.GetReferencedAssemblies().Select(r => r.Name!))
            {
                var target = DependencyRules.Classify(reference);
                var crossesModule = target.Kind == ProjectKind.Module && target.Module != source.Module && target.Layer != Layer.Contracts;
                var innerUsesFramework = source.Layer is Layer.Domain or Layer.Contracts or Layer.Application
                    && DependencyRules.IsFrameworkPackage(reference);
                if (crossesModule || innerUsesFramework)
                {
                    violations.Add($"{assembly.GetName().Name} -> {reference}");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static List<Assembly> LoadDocRelayAssemblies() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "DocRelay.*.dll")
            .Where(path => !Path.GetFileName(path).Contains("Tests", StringComparison.Ordinal))
            .Select(path => Assembly.LoadFrom(path))
            .ToList();
}
