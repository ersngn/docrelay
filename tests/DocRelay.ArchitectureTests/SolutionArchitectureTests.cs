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
    /// Second line of defence on compiled output. Project references are transitive, so a csproj-only
    /// check cannot see e.g. Endpoints code using its own Domain via Application. Compiled references
    /// list only assemblies whose types are actually used, so the full layer rules apply without false positives.
    /// </summary>
    [Fact]
    public void Compiled_assemblies_respect_layering()
    {
        var assemblies = LoadDocRelayAssemblies();
        Assert.Contains(assemblies, a => a.GetName().Name == "DocRelay.Collections.Domain");
        Assert.Contains(assemblies, a => a.GetName().Name == DependencyRules.BuildingBlocksEndpoints);

        var violations = new List<string>();
        foreach (var assembly in assemblies)
        {
            var name = assembly.GetName().Name!;
            var source = DependencyRules.Classify(name);
            foreach (var reference in assembly.GetReferencedAssemblies().Select(r => r.Name!))
            {
                var innerUsesFramework = (source.Kind is ProjectKind.SharedKernel or ProjectKind.BuildingBlocksApplication
                        || (source.Kind == ProjectKind.Module && source.Layer is Layer.Domain or Layer.Contracts or Layer.Application))
                    && DependencyRules.IsFrameworkPackage(reference);
                if (innerUsesFramework || DependencyRules.IsForbiddenPersistenceReference(name, reference)
                    || !DependencyRules.IsCompiledReferenceAllowed(name, reference))
                {
                    violations.Add($"{name} -> {reference}");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    /// <summary>
    /// csproj parsing cannot see references injected by nested Directory.Build.* files or by
    /// GlobalPackageReference (which adds a package to every project, including Domain).
    /// </summary>
    [Fact]
    public void No_hidden_build_imports_can_inject_dependencies()
    {
        var nested = Directory.EnumerateFiles(Path.Combine(_root, "src"), "Directory.Build.*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(_root, "src"), "Directory.Packages.props", SearchOption.AllDirectories))
            .Select(path => Path.GetRelativePath(_root, path))
            .ToList();
        Assert.True(nested.Count == 0, "Nested build files under src/ are not allowed: " + string.Join(", ", nested));

        foreach (var file in new[] { "Directory.Build.props", "Directory.Packages.props", "Directory.Build.targets" })
        {
            var path = Path.Combine(_root, file);
            if (!File.Exists(path))
            {
                continue;
            }

            var document = XDocument.Load(path);
            Assert.Empty(document.Descendants("GlobalPackageReference"));
            Assert.Empty(document.Descendants("PackageReference"));
            Assert.Empty(document.Descendants("Reference"));
        }
    }

    private static List<Assembly> LoadDocRelayAssemblies() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "DocRelay.*.dll")
            .Where(path => !Path.GetFileName(path).Contains("Tests", StringComparison.Ordinal))
            .Select(path => Assembly.LoadFrom(path))
            .ToList();
}
