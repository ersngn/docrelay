namespace DocRelay.ArchitectureTests;

public enum Layer { Domain, Application, Infrastructure, Contracts, Endpoints }

public enum ProjectKind { SharedKernel, BuildingBlocksApplication, BuildingBlocksInfrastructure, BuildingBlocksEndpoints, Module, Host, Unknown }

public sealed record ProjectClassification(ProjectKind Kind, string? Module = null, Layer? Layer = null);

/// <summary>
/// Dependency rules from SAD §03 "Bağımlılık kuralları" and §04. Domain depends on SharedKernel only;
/// Application depends on its own Domain plus other modules' Contracts; Infrastructure implements ports;
/// Endpoints invoke Application; hosts are the only composition roots. No module may reference another
/// module's Domain, Application, Infrastructure or Endpoints, and module dependencies must be acyclic.
/// </summary>
public static class DependencyRules
{
    public const string SharedKernel = "DocRelay.SharedKernel";
    public const string BuildingBlocksApplication = "DocRelay.BuildingBlocks.Application";
    public const string BuildingBlocksInfrastructure = "DocRelay.BuildingBlocks.Infrastructure";
    public const string BuildingBlocksEndpoints = "DocRelay.BuildingBlocks.Endpoints";

    /// <summary>Bounded contexts approved in SAD §03.</summary>
    public static readonly IReadOnlyList<string> Modules =
    [
        "Identity", "Workspaces", "Contacts", "Templates", "Collections", "Access",
        "Documents", "Automation", "Billing", "Exports", "Audit", "Reporting",
    ];

    public static readonly IReadOnlyList<string> Hosts = ["DocRelay.Api", "DocRelay.Worker", "DocRelay.Migrator"];

    // Endpoints invoke Application only; they must never touch persistence directly (ADR-013).
    private static readonly string[] PersistencePackagePrefixes = ["Microsoft.EntityFrameworkCore", "Npgsql"];

    public static bool IsForbiddenPersistenceReference(string sourceProject, string packageOrAssembly)
    {
        var source = Classify(sourceProject);
        return source.Kind == ProjectKind.Module && source.Layer == Layer.Endpoints
            && PersistencePackagePrefixes.Any(prefix => packageOrAssembly.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    // Framework-dependent packages that must never enter Domain or Contracts (SAD §04 coding standards).
    private static readonly string[] ForbiddenInnerPackagePrefixes =
        ["Microsoft.EntityFrameworkCore", "Npgsql", "Microsoft.AspNetCore", "FluentValidation", "MediatR", "Paddle"];

    /// <summary>
    /// FluentValidation is adopted only behind the validation port, in Infrastructure projects (ADR-014
    /// decision 2): BuildingBlocks.Infrastructure (adapter) and module Infrastructure (validators).
    /// </summary>
    public static bool IsForbiddenValidationReference(string sourceProject, string packageOrAssembly)
    {
        if (!packageOrAssembly.StartsWith("FluentValidation", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var source = Classify(sourceProject);
        var isInfrastructure = source.Kind == ProjectKind.BuildingBlocksInfrastructure
            || (source.Kind == ProjectKind.Module && source.Layer == Layer.Infrastructure);
        return !isInfrastructure && source.Kind != ProjectKind.Host;
    }

    public static ProjectClassification Classify(string projectName)
    {
        switch (projectName)
        {
            case SharedKernel: return new(ProjectKind.SharedKernel);
            case BuildingBlocksApplication: return new(ProjectKind.BuildingBlocksApplication);
            case BuildingBlocksInfrastructure: return new(ProjectKind.BuildingBlocksInfrastructure);
            case BuildingBlocksEndpoints: return new(ProjectKind.BuildingBlocksEndpoints);
        }

        if (Hosts.Contains(projectName))
        {
            return new(ProjectKind.Host);
        }

        var parts = projectName.Split('.');
        if (parts.Length == 3 && parts[0] == "DocRelay" && Modules.Contains(parts[1])
            && Enum.TryParse<Layer>(parts[2], ignoreCase: false, out var layer))
        {
            return new(ProjectKind.Module, parts[1], layer);
        }

        return new(ProjectKind.Unknown);
    }

    /// <summary>Module cycles are reported against the registry (ADR-019 §2.2), which is empty: every cycle fails.</summary>
    public static IReadOnlyList<string> FindViolations(IReadOnlyCollection<ProjectInfo> projects) => FindViolations(projects, ModuleCycleRegistry.Entries);

    /// <summary>
    /// The same against other entries. A cycle inside the members of an entry is left to ARCH-C2, which compares the entry with the project files and the compiled code in both directions.
    /// </summary>
    internal static IReadOnlyList<string> FindViolations(IReadOnlyCollection<ProjectInfo> projects, IReadOnlyList<ModuleCycle> registry)
    {
        var violations = new List<string>();

        foreach (var project in projects)
        {
            var source = Classify(project.Name);
            if (source.Kind == ProjectKind.Unknown)
            {
                violations.Add($"{project.Name}: project name does not match an approved building block, module layer or host.");
                continue;
            }

            foreach (var reference in project.ProjectReferences)
            {
                if (!IsAllowed(source, Classify(reference)))
                {
                    violations.Add($"{project.Name} -> {reference}: reference not allowed by module dependency rules.");
                }
            }

            violations.AddRange(CheckFrameworkIndependence(project, source));
        }

        violations.AddRange(FindModuleCycles(projects).Where(cycle => !registry.Any(e => cycle.Split(": ")[1].Split(" -> ").All(e.Members.Contains))));
        return violations;
    }

    /// <summary>
    /// Applies the same layer rules to a compiled assembly reference. SDK project references are
    /// transitive, so e.g. Endpoints can compile against its own Domain through Application; only the
    /// compiled output reveals such use. Non-DocRelay assemblies are covered by the package rules.
    /// </summary>
    public static bool IsCompiledReferenceAllowed(string sourceAssembly, string referencedAssembly)
    {
        if (!referencedAssembly.StartsWith("DocRelay.", StringComparison.Ordinal))
        {
            return true;
        }

        var source = Classify(sourceAssembly);
        return source.Kind == ProjectKind.Unknown || IsAllowed(source, Classify(referencedAssembly));
    }

    private static bool IsAllowed(ProjectClassification source, ProjectClassification target)
    {
        if (target.Kind == ProjectKind.Unknown)
        {
            return false;
        }

        bool Own(params Layer[] layers) =>
            target.Kind == ProjectKind.Module && target.Module == source.Module && layers.Contains(target.Layer!.Value);
        bool OtherModuleContracts() =>
            target.Kind == ProjectKind.Module && target.Module != source.Module && target.Layer == Layer.Contracts;
        bool Kind(params ProjectKind[] kinds) => kinds.Contains(target.Kind);

        return source.Kind switch
        {
            ProjectKind.SharedKernel => false,
            ProjectKind.BuildingBlocksApplication => Kind(ProjectKind.SharedKernel),
            ProjectKind.BuildingBlocksInfrastructure => Kind(ProjectKind.SharedKernel, ProjectKind.BuildingBlocksApplication),
            ProjectKind.BuildingBlocksEndpoints => Kind(ProjectKind.SharedKernel, ProjectKind.BuildingBlocksApplication),
            // Hosts compose modules through Infrastructure (services) and Endpoints (routes), never other hosts.
            ProjectKind.Host => target.Kind != ProjectKind.Host
                && (target.Kind != ProjectKind.Module || target.Layer is Layer.Infrastructure or Layer.Endpoints),
            ProjectKind.Module => source.Layer switch
            {
                Layer.Domain => Kind(ProjectKind.SharedKernel),
                // Contracts are the public surface: plain DTOs/events, no dependency on any implementation.
                Layer.Contracts => false,
                Layer.Application => Kind(ProjectKind.SharedKernel, ProjectKind.BuildingBlocksApplication)
                    || Own(Layer.Domain, Layer.Contracts) || OtherModuleContracts(),
                Layer.Infrastructure => Kind(ProjectKind.SharedKernel, ProjectKind.BuildingBlocksApplication, ProjectKind.BuildingBlocksInfrastructure)
                    || Own(Layer.Domain, Layer.Application, Layer.Contracts) || OtherModuleContracts(),
                // Endpoints invoke Application only (SAD §03); no persistence/storage building block.
                Layer.Endpoints => Kind(ProjectKind.SharedKernel, ProjectKind.BuildingBlocksApplication, ProjectKind.BuildingBlocksEndpoints)
                    || Own(Layer.Application, Layer.Contracts),
                _ => false,
            },
            _ => false,
        };
    }

    private static IEnumerable<string> CheckFrameworkIndependence(ProjectInfo project, ProjectClassification source)
    {
        var isInner = source.Kind == ProjectKind.SharedKernel
            || (source.Kind == ProjectKind.Module && source.Layer is Layer.Domain or Layer.Contracts);
        var isApplication = source.Kind == ProjectKind.BuildingBlocksApplication
            || (source.Kind == ProjectKind.Module && source.Layer == Layer.Application);

        foreach (var package in project.PackageReferences.Where(p => IsForbiddenPersistenceReference(project.Name, p)))
        {
            yield return $"{project.Name}: package '{package}' not allowed in Endpoints; persistence belongs to Infrastructure.";
        }

        foreach (var package in project.PackageReferences.Where(p => IsForbiddenValidationReference(project.Name, p)))
        {
            yield return $"{project.Name}: package '{package}' allowed only in Infrastructure projects (ADR-014).";
        }

        if (isInner || isApplication)
        {
            // Raw <Reference> items bypass package management and review entirely.
            foreach (var assembly in project.AssemblyReferences)
            {
                yield return $"{project.Name}: raw assembly reference '{assembly}' not allowed; use a reviewed PackageReference in an outer layer.";
            }
        }

        if (isInner)
        {
            foreach (var package in project.PackageReferences)
            {
                yield return $"{project.Name}: package '{package}' not allowed; Domain, Contracts and SharedKernel must stay dependency-free.";
            }

            foreach (var framework in project.FrameworkReferences)
            {
                yield return $"{project.Name}: framework reference '{framework}' not allowed in Domain/Contracts/SharedKernel.";
            }
        }
        else if (isApplication)
        {
            foreach (var package in project.PackageReferences.Where(IsFrameworkPackage))
            {
                yield return $"{project.Name}: package '{package}' not allowed in Application; implement it behind a port in Infrastructure.";
            }

            foreach (var framework in project.FrameworkReferences)
            {
                yield return $"{project.Name}: framework reference '{framework}' not allowed in Application.";
            }
        }
    }

    public static bool IsFrameworkPackage(string packageOrAssembly) =>
        // NuGet package IDs are case-insensitive.
        ForbiddenInnerPackagePrefixes.Any(prefix => packageOrAssembly.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Module-level graph: module A depends on B when any A project references any B project.</summary>
    public static IEnumerable<string> FindModuleCycles(IReadOnlyCollection<ProjectInfo> projects)
    {
        var edges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var source = Classify(project.Name);
            if (source.Kind != ProjectKind.Module)
            {
                continue;
            }

            foreach (var reference in project.ProjectReferences)
            {
                var target = Classify(reference);
                if (target.Kind == ProjectKind.Module && target.Module != source.Module)
                {
                    if (!edges.TryGetValue(source.Module!, out var set))
                    {
                        edges[source.Module!] = set = new HashSet<string>(StringComparer.Ordinal);
                    }

                    set.Add(target.Module!);
                }
            }
        }

        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 = visiting, 2 = done
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var stack = new List<string>();

        IEnumerable<string> Visit(string node)
        {
            state[node] = 1;
            stack.Add(node);
            foreach (var next in edges.GetValueOrDefault(node) ?? [])
            {
                if (state.GetValueOrDefault(next) == 1)
                {
                    var cycle = stack.Skip(stack.IndexOf(next)).Append(next).ToList();
                    var key = string.Join(",", cycle.Distinct().Order(StringComparer.Ordinal));
                    if (reported.Add(key))
                    {
                        yield return $"Module dependency cycle: {string.Join(" -> ", cycle)}";
                    }
                }
                else if (state.GetValueOrDefault(next) == 0)
                {
                    foreach (var violation in Visit(next))
                    {
                        yield return violation;
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
        }

        foreach (var node in edges.Keys.Order(StringComparer.Ordinal).ToList())
        {
            if (state.GetValueOrDefault(node) == 0)
            {
                foreach (var violation in Visit(node))
                {
                    yield return violation;
                }
            }
        }
    }
}
