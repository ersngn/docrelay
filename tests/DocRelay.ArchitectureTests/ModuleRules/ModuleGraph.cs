namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>An edge between two modules.</summary>
internal readonly record struct Edge(string Source, string Target)
{
    public override string ToString() => $"{Source} -> {Target}";
}

/// <summary>The edges between modules, by where they are visible (ADR-019 §2.2).</summary>
/// <param name="InProjects">A project of the source reaches one of the target through project references, directly or not.</param>
/// <param name="InCode">An assembly of the source references one of the target.</param>
/// <param name="WithTypes">Code of the source names a type of the target. A constant or <c>nameof</c> leaves none.</param>
/// <param name="Unexplained">References between assemblies that no path of project references explains, by the edge they belong to.</param>
internal sealed record ModuleEdges(IReadOnlySet<Edge> InProjects, IReadOnlySet<Edge> InCode, IReadOnlySet<Edge> WithTypes, ILookup<Edge, string> Unexplained)
{
    public static ModuleEdges Of(CompiledSolution solution)
    {
        var projects = solution.Projects.ToDictionary(static p => p.Name, StringComparer.Ordinal);
        IReadOnlyCollection<string> ReferencesOf(string name) => projects.TryGetValue(name, out var project) ? project.ProjectReferences : [];
        var reachable = projects.Keys.ToDictionary(static p => p, p => Graph.Reachable(p, ReferencesOf), StringComparer.Ordinal);
        var inProjects = from project in reachable from target in project.Value select Between(solution, project.Key, target);
        var references = (from assembly in solution.Assemblies from target in assembly.References select (assembly.Name, Target: target)).ToList();
        var withTypes = from assembly in solution.Assemblies
                        from mention in assembly.Types.SelectMany(static t => t.Mentions).Concat(assembly.OwnMentions)
                        select Between(solution, assembly.Name, mention.Type.Assembly);
        return new ModuleEdges(
            inProjects.OfType<Edge>().ToHashSet(),
            references.Select(r => Between(solution, r.Name, r.Target)).OfType<Edge>().ToHashSet(),
            withTypes.OfType<Edge>().ToHashSet(),
            references.Where(r => Between(solution, r.Name, r.Target) is not null && !(reachable.TryGetValue(r.Name, out var paths) && paths.Contains(r.Target)))
                .ToLookup(r => Between(solution, r.Name, r.Target)!.Value, static r => $"{r.Name} -> {r.Target}"));
    }

    private static Edge? Between(CompiledSolution solution, string source, string target) =>
        solution.ModuleOf(source) is { } from && solution.ModuleOf(target) is { } to && from != to ? new Edge(from, to) : null;
}

/// <summary>Searches in directed graphs. The results are sorted, so they do not depend on the order of the input.</summary>
internal static class Graph
{
    /// <summary>Every node that is reached from another one over one or more edges.</summary>
    public static HashSet<string> Reachable(string from, Func<string, IEnumerable<string>> next)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(next(from));
        while (pending.TryDequeue(out var node))
        {
            if (seen.Add(node))
            {
                foreach (var target in next(node))
                {
                    pending.Enqueue(target);
                }
            }
        }

        return seen;
    }

    /// <summary>The groups of nodes that reach each other. A node that does not reach itself is in none.</summary>
    public static List<string[]> Components(IReadOnlyCollection<Edge> edges)
    {
        var targets = edges.ToLookup(static e => e.Source, static e => e.Target, StringComparer.Ordinal);
        var reachable = edges.SelectMany(static e => new[] { e.Source, e.Target }).Distinct(StringComparer.Ordinal)
            .ToDictionary(static n => n, n => Reachable(n, s => targets[s]), StringComparer.Ordinal);
        return [.. reachable.Where(static n => n.Value.Contains(n.Key))
            .Select(n => n.Value.Where(other => reachable[other].Contains(n.Key)).Order(StringComparer.Ordinal).ToArray())
            .DistinctBy(static c => string.Join('|', c)).OrderBy(static c => c[0], StringComparer.Ordinal)];
    }
}

/// <summary>ARCH-C1 and ARCH-C2: cycles of projects, of assemblies and of modules.</summary>
internal static class ModuleGraphRules
{
    /// <summary>ARCH-C1: neither the projects nor the assemblies may form a cycle, registered or not.</summary>
    public static List<string> Cycles(CompiledSolution solution) =>
    [
        .. Cycles("project", [.. from project in solution.Projects from target in project.ProjectReferences select new Edge(project.Name, target)]),
        .. Cycles("assembly", [.. from assembly in solution.Assemblies from target in assembly.References select new Edge(assembly.Name, target)]),
    ];

    public static IEnumerable<string> Cycles(string graph, IReadOnlyCollection<Edge> edges) => Graph.Components(edges).Select(c => $"{graph} cycle: {string.Join(", ", c)}");

    /// <summary>
    /// ARCH-C2: every cycle of modules equals one registry entry, and every entry equals one cycle. Inside a cycle the project files and the compiled
    /// code agree, and each edge names a type. The registry may be empty.
    /// </summary>
    public static List<string> Violations(ModuleEdges edges, IReadOnlyList<ModuleCycle> registry)
    {
        var all = edges.InProjects.Union(edges.InCode).ToHashSet();
        var cycles = Graph.Components(all);
        var found = new List<string>();
        foreach (var cycle in cycles)
        {
            var inside = all.Where(e => cycle.Contains(e.Source) && cycle.Contains(e.Target)).ToHashSet();
            switch (registry.Where(e => Same(e, cycle)).ToList())
            {
                case []:
                    found.Add($"module cycle {{{string.Join(", ", cycle)}}} is not registered: {string.Join(", ", inside.Order(ByName))}");
                    break;
                case [var entry]:
                    found.AddRange(CompareEdges(entry, inside, edges));
                    break;
                default:
                    found.Add($"module cycle {{{string.Join(", ", cycle)}}} is registered more than once");
                    break;
            }
        }

        found.AddRange(registry.Where(e => !cycles.Any(c => Same(e, c))).Select(static e => $"registry entry {e}: the code has no such cycle"));
        return found;
    }

    private static IEnumerable<string> CompareEdges(ModuleCycle entry, HashSet<Edge> inside, ModuleEdges edges)
    {
        var registered = entry.Edges.Select(static e => new Edge(e.Source, e.Target)).ToHashSet();
        foreach (var edge in inside.Union(registered).Order(ByName))
        {
            var why = !registered.Contains(edge) ? "is not registered"
                : !inside.Contains(edge) ? "is registered, but the code has none"
                : !edges.InCode.Contains(edge) ? "stands only in the project files"
                : !edges.InProjects.Contains(edge) ? "stands only in the compiled code"
                : !edges.WithTypes.Contains(edge) ? "names no type"
                : null;
            if (why is not null)
            {
                yield return $"registry entry {entry}: edge {edge} {why}";
            }

            foreach (var reference in edges.Unexplained[edge].Order(StringComparer.Ordinal))
            {
                yield return $"registry entry {entry}: no project reference explains {reference}";
            }
        }
    }

    private static bool Same(ModuleCycle entry, string[] cycle) => entry.Members.Order(StringComparer.Ordinal).SequenceEqual(cycle, StringComparer.Ordinal);

    private static readonly Comparer<Edge> ByName = Comparer<Edge>.Create(static (a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
}
