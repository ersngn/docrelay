using System.Reflection;
using System.Text.RegularExpressions;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// ARCH-C6, the shape of the registry (ADR-019 §2.2, §2.3, §2.6): what an entry has to say, and that everything it names exists.
/// <see cref="Violations"/> is the whole check of a registry against a solution.
/// </summary>
internal static partial class RegistryRules
{
    /// <summary>ARCH-C2 to ARCH-C6 for every registered cycle. With an empty registry any module cycle is a violation.</summary>
    /// <param name="solution">The compiled solution.</param>
    /// <param name="registry">The registered cycles.</param>
    /// <param name="settings">What the lock-order check knows.</param>
    /// <param name="testAssembly">Gives the compiled assembly of a test project in the running configuration, or null.</param>
    public static List<string> Violations(CompiledSolution solution, IReadOnlyList<ModuleCycle> registry, LockOrderSettings settings, Func<string, AssemblyModel?> testAssembly) =>
    [
        .. ModuleGraphRules.Violations(ModuleEdges.Of(solution), registry),
        .. Shape(solution, registry, testAssembly),
        .. registry.SelectMany(entry => entry.Edges).SelectMany(edge => EdgeRules.Types(solution, edge).Concat(EdgeRules.Events(solution, edge))),
        .. registry.Count == 0 ? PortRules.Violations(solution) : registry.SelectMany(entry => PortRules.Violations(solution, entry.Members)).Distinct(),
        .. registry.SelectMany(entry => LockOrder.Check(solution.Catalog, solution.LockOrderScope(entry.Members), entry.Methods, settings).Violations),
        .. from recheck in settings.Rechecks
           from method in recheck.OnlyFor ?? []
           where !registry.Any(entry => entry.Methods.CommandHandlers.Any(row => row.Method == method && LeadsTo(entry.Methods, row.Rechecks, recheck.Member)))
           select $"{recheck.Member} is approved for {method}, but no registry entry lists the two together",
    ];

    /// <summary>Whether some re-check is the wanted one, or an own method that leads to it over any number of steps.</summary>
    private static bool LeadsTo(LockOrderRows rows, IReadOnlyList<string> rechecks, string wanted) =>
        Graph.Reachable("", from => from.Length == 0 ? rechecks : rows.OwnRechecks.Where(r => r.Method == from).SelectMany(static r => r.LeadsTo)).Contains(wanted);

    /// <summary>The configuration of the running tests, Release or Debug.</summary>
    public static string Configuration { get; } = typeof(RegistryRules).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;

    /// <summary>The compiled assembly of a test project, from the output that belongs to the running configuration (ADR-019 §2.6).</summary>
    public static AssemblyModel? ReadTestAssembly(string project)
    {
        var path = Path.Combine(ProjectGraph.FindRepositoryRoot(), "tests", project, "bin", Configuration, "net10.0", project + ".dll");
        return File.Exists(path) ? AssemblyReader.Read(path) : null;
    }

    public static List<string> Shape(CompiledSolution solution, IReadOnlyList<ModuleCycle> registry, Func<string, AssemblyModel?> testAssembly) =>
    [
        .. registry.SelectMany(static e => e.Members.Distinct(StringComparer.Ordinal)).CountBy(static m => m, StringComparer.Ordinal).Where(static c => c.Value > 1)
            .Select(static c => $"{c.Key} is a member of more than one registry entry"),
        .. registry.SelectMany(entry => Shape(solution, entry, testAssembly).Select(why => $"registry entry {entry}: {why}")),
    ];

    private static IEnumerable<string> Shape(CompiledSolution solution, ModuleCycle entry, Func<string, AssemblyModel?> testAssembly)
    {
        if (entry.Members.Distinct(StringComparer.Ordinal).Count() < 2 || entry.Members.Distinct(StringComparer.Ordinal).Count() != entry.Members.Count)
        {
            yield return "needs two or more different members";
        }

        foreach (var member in entry.Members.Where(m => !solution.TypesOf(m).Any()))
        {
            yield return $"{member} is no module";
        }

        if (!DesignPath().IsMatch(entry.Approval.Design) || !CommitId().IsMatch(entry.Approval.Commit) || entry.Approval.Date == default
            || string.IsNullOrWhiteSpace(entry.Approval.OwnerApproval))
        {
            yield return "needs the approving design under docs/, its commit, the date and the owner's approval";
        }

        if (entry.LockOrder.Count < 2 || entry.LockOrder.Any(string.IsNullOrWhiteSpace) || entry.LockOrder.Distinct(StringComparer.Ordinal).Count() != entry.LockOrder.Count)
        {
            yield return "needs a lock order of two or more different steps";
        }

        foreach (var violation in OfEdges(solution, entry).Concat(OfTests(entry, testAssembly)).Concat(OfMethods(entry)))
        {
            yield return violation;
        }
    }

    // ---------- edges and the kinds of their types ----------

    private static IEnumerable<string> OfEdges(CompiledSolution solution, ModuleCycle entry)
    {
        foreach (var edge in entry.Edges)
        {
            var name = new Edge(edge.Source, edge.Target);
            if (edge.Source == edge.Target || !entry.Members.Contains(edge.Source) || !entry.Members.Contains(edge.Target))
            {
                yield return $"edge {name} does not connect two members";
            }

            if (entry.Edges.Count(e => e.Source == edge.Source && e.Target == edge.Target) > 1 || edge.Types.DistinctBy(static t => t.FullName).Count() != edge.Types.Count)
            {
                yield return $"edge {name} or one of its types stands there twice";
            }

            if (edge.Types.Count == 0)
            {
                yield return $"edge {name} allows no type";
            }

            foreach (var type in edge.Types)
            {
                if (WhyNotAllowed(solution, edge, type) is { } why)
                {
                    yield return $"edge {name} allows {type.FullName} as {type.Kind}, but {why}";
                }
            }
        }
    }

    /// <summary>Only ports, events and the types of their public surface can be allowed, and only types that nobody outside can derive from.</summary>
    private static string? WhyNotAllowed(CompiledSolution solution, ModuleEdge edge, AllowedType allowed)
    {
        var contracts = solution.TypesOf(edge.Target).Where(t => solution.IsContracts(t.Assembly.Name)).ToDictionary(static t => t.FullName, StringComparer.Ordinal);
        if (!contracts.TryGetValue(allowed.FullName, out var type))
        {
            return $"the Contracts of {edge.Target} have no such type";
        }

        if (!type.IsInterface && !type.IsSealed && !ContractsRules.IsClosedHierarchy(solution, type))
        {
            return "it is not sealed";
        }

        bool IsRoot(TypeModel t) => allowed.Kind == AllowedKind.Port ? t.IsInterface : IsEvent(t);
        var roots = edge.Types.Where(t => t.Kind == allowed.Kind).Select(t => contracts.GetValueOrDefault(t.FullName)).OfType<TypeModel>().Where(IsRoot);
        return IsRoot(type) || roots.Any(root => Surface(solution, root).Contains(type)) ? null
            : allowed.Kind == AllowedKind.Port ? "it is neither an interface nor in the public surface of an allowed one"
            : "it is neither a sealed record with the constants Name and SchemaVersion nor in the public surface of an allowed one";
    }

    private static bool IsEvent(TypeModel type) => type.IsSealed && type.Methods.Any(static m => m.Name == "<Clone>$") && EdgeRules.NameOf(type) is { Length: > 0 }
        && type.Fields.Any(static f => f is { Name: "SchemaVersion", IsLiteral: true, Constant: int });

    /// <summary>
    /// Every type of the same Contracts that the public members of a type name, over any number of steps. A closed hierarchy brings its subtypes.
    /// </summary>
    public static HashSet<TypeModel> Surface(CompiledSolution solution, TypeModel root)
    {
        var surface = new HashSet<TypeModel>();
        var pending = new Queue<TypeModel>([root]);
        while (pending.TryDequeue(out var type))
        {
            if (!surface.Add(type))
            {
                continue;
            }

            var named = type.Methods.Where(static m => m.Access == MethodAttributes.Public).SelectMany(static m => m.Signature.ParameterTypes.Add(m.Signature.ReturnType))
                .Concat(type.Fields.Where(static f => (f.Flags & FieldAttributes.FieldAccessMask) == FieldAttributes.Public).Select(static f => f.Type))
                .Concat(type.Interfaces).Concat(type.BaseType is { } b ? [b] : []);
            foreach (var next in named.SelectMany(static t => t.Definitions()).Select(solution.Catalog.Read).OfType<TypeModel>().Where(t => t.Assembly == root.Assembly)
                .Concat(type.IsAbstract && !type.IsInterface ? solution.Types.Where(t => t.Assembly == root.Assembly && solution.Catalog.Derives(t, type.Id)) : []))
            {
                pending.Enqueue(next);
            }
        }

        return surface;
    }

    // ---------- interleaving tests ----------

    private static IEnumerable<string> OfTests(ModuleCycle entry, Func<string, AssemblyModel?> testAssembly)
    {
        if (entry.InterleavingTests.Count == 0)
        {
            yield return "names no interleaving test";
        }

        foreach (var project in entry.InterleavingTests.GroupBy(static t => t.Project, StringComparer.Ordinal))
        {
            if (testAssembly(project.Key) is not { } assembly)
            {
                yield return $"the test project {project.Key} is not built in this configuration";
                continue;
            }

            foreach (var test in project)
            {
                var methods = assembly.Types.SelectMany(static t => t.Methods).Where(m => m.ToString() == test.Method).ToList();
                if (methods.Count == 0)
                {
                    yield return $"{project.Key} has no {test.Method}";
                }
                else if (!methods.Any(static m => m.Attributes.Any(static a => a is "Xunit.FactAttribute" or "Xunit.TheoryAttribute")))
                {
                    yield return $"{test.Method} is no test";
                }
            }
        }
    }

    // ---------- methods ----------

    /// <summary>
    /// Every method carries its signature, every row stands there once, and every exception has a reason. Whether a row fits the code is checked with
    /// the lock order.
    /// </summary>
    private static IEnumerable<string> OfMethods(ModuleCycle entry)
    {
        var rows = entry.Methods;
        foreach (var method in rows.CommandHandlers.SelectMany(static r => r.Rechecks.Append(r.Method)).Concat(rows.OwnRechecks.SelectMany(static r => r.LeadsTo.Append(r.Method)))
            .Concat(rows.JobExceptions.SelectMany(static r => new[] { r.Method, r.PortMember })).Distinct(StringComparer.Ordinal).Where(static m => !Signature().IsMatch(m)))
        {
            yield return $"{(method.Length == 0 ? "a method without a name" : method)} is written without its signature";
        }

        foreach (var twice in rows.CommandHandlers.Select(static r => r.Method).Concat(rows.OwnRechecks.Select(static r => r.Method))
            .Concat(rows.JobExceptions.Select(static r => $"{r.Method} for {r.PortMember}")).CountBy(static m => m, StringComparer.Ordinal).Where(static c => c.Value > 1))
        {
            yield return $"{twice.Key} is listed more than once";
        }

        foreach (var exception in rows.JobExceptions.Where(static r => string.IsNullOrWhiteSpace(r.Reason)))
        {
            yield return $"the exception of {exception.Method} has no reason";
        }
    }

    [GeneratedRegex(@"^docs/[\w./-]+\.md$")]
    private static partial Regex DesignPath();

    [GeneratedRegex("^[0-9a-f]{7,40}$")]
    private static partial Regex CommitId();

    [GeneratedRegex(@"^[^\s()]+\.[^\s().]+\(.*\):\S+$")]
    private static partial Regex Signature();
}
