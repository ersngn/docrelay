using System.Collections.Concurrent;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>What the rules look at: every compiled assembly, the project graph, and which module each assembly belongs to.</summary>
internal sealed class CompiledSolution
{
    private readonly Func<string, ProjectClassification> _classify;
    private readonly ConcurrentDictionary<string, ProjectClassification> _classified = new(StringComparer.Ordinal);
    private readonly Lazy<IReadOnlyList<MethodModel>> _takingAProvider;

    /// <param name="assemblies">The assemblies that were read.</param>
    /// <param name="projects">Their projects.</param>
    /// <param name="platform">The types of frameworks and packages.</param>
    /// <param name="classify">Which assembly belongs to which module; the fixtures bring their own.</param>
    public CompiledSolution(IReadOnlyList<AssemblyModel> assemblies, IReadOnlyCollection<ProjectInfo> projects, PlatformTypes platform, Func<string, ProjectClassification>? classify = null)
    {
        (Assemblies, Projects, _classify) = (assemblies, projects, classify ?? DependencyRules.Classify);
        Catalog = new TypeCatalog(assemblies, platform);
        Types = [.. assemblies.SelectMany(static a => a.Types)];
        _takingAProvider = new(() => [.. Types.SelectMany(static t => t.Methods).Where(m => m.Signature.ParameterTypes.Any(p => Catalog.Is(p, "System.IServiceProvider")))]);
    }

    public IReadOnlyList<AssemblyModel> Assemblies { get; }

    public IReadOnlyCollection<ProjectInfo> Projects { get; }

    public TypeCatalog Catalog { get; }

    public IReadOnlyList<TypeModel> Types { get; }

    /// <summary>The interfaces that modules declare in their Contracts.</summary>
    public IEnumerable<TypeModel> Ports => Types.Where(t => t.IsInterface && IsContracts(t.Assembly.Name));

    /// <summary>The methods and lambdas that take a service provider of any kind.</summary>
    public IReadOnlyList<MethodModel> MethodsThatTakeAProvider => _takingAProvider.Value;

    /// <summary>
    /// Reads one DLL for each project under <c>src</c> from the output of the running tests, so that each run checks the configuration it was built
    /// in (ARCH-C8).
    /// </summary>
    public static CompiledSolution ReadProduction()
    {
        var projects = ProjectGraph.LoadSourceProjects(ProjectGraph.FindRepositoryRoot());
        return new CompiledSolution([.. projects.Select(static p => AssemblyReader.Read(Path.Combine(AppContext.BaseDirectory, p.Name + ".dll")))], projects, PlatformTypes.OfTestHost());
    }

    public string? ModuleOf(string assembly) => Classify(assembly) is { Kind: ProjectKind.Module } project ? project.Module : null;

    public string? ModuleOf(TypeModel type) => ModuleOf(type.Assembly.Name);

    public bool IsContracts(string assembly) => Classify(assembly) is { Kind: ProjectKind.Module, Layer: Layer.Contracts };

    public IEnumerable<TypeModel> TypesOf(string module) => Types.Where(t => ModuleOf(t) == module);

    /// <summary>
    /// The scope of the lock-order check for modules that are members of one component: the interfaces in the Contracts of another member are ports.
    /// </summary>
    public LockOrderScope LockOrderScope(IReadOnlyCollection<string> members) => new(
        [.. Types.Where(t => ModuleOf(t) is { } module && members.Contains(module))],
        [.. Types.Where(t => ModuleOf(t) is null)],
        ModuleOf,
        (type, member) => IsContracts(member.DeclaringType.Id.Assembly) && ModuleOf(member.DeclaringType.Id.Assembly) is { } owner && members.Contains(owner) && owner != ModuleOf(type)
            && Catalog.Read(member.DeclaringType.Id) is { IsInterface: true });

    private ProjectClassification Classify(string assembly) => _classified.GetOrAdd(assembly, _classify);
}
