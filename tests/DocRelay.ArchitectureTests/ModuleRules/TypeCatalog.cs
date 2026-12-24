using System.Collections.Immutable;

namespace DocRelay.ArchitectureTests.ModuleRules;

internal enum TypeKind
{
    Class,
    Struct,
    Enum,
    Interface,
    Delegate,

    /// <summary><c>object</c>, also as <c>dynamic</c>: it can hold everything.</summary>
    Object,

    /// <summary>An array, a pointer, a type parameter: no type definition of its own.</summary>
    None,
}

/// <summary>
/// The types of the frameworks and packages, read from the assembly that defines them, type forwards included. What cannot be found is an error. Its
/// answers never change, so several solutions may share one.
/// </summary>
/// <param name="assemblies">The paths of the framework and package assemblies.</param>
internal sealed class PlatformTypes(IEnumerable<string> assemblies)
{
    private readonly Dictionary<string, string> _paths = assemblies.DistinctBy(static p => Path.GetFileNameWithoutExtension(p), StringComparer.Ordinal)
        .ToDictionary(static p => Path.GetFileNameWithoutExtension(p)!, StringComparer.Ordinal);
    private readonly Dictionary<string, AssemblyReader> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeId, (TypeKind Kind, ImmutableArray<TypeId> Parents)> _found = [];
    private readonly Lock _gate = new();

    /// <summary>What the running test host itself resolves: both shared frameworks and the packages beside the tests.</summary>
    public static PlatformTypes OfTestHost() => new(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>What a type is and what it directly implements or derives from.</summary>
    public (TypeKind Kind, ImmutableArray<TypeId> Parents) Find(TypeId id)
    {
        lock (_gate)
        {
            if (_found.TryGetValue(id, out var known))
            {
                return known;
            }

            var assembly = id.Assembly;
            for (var hops = 0; hops < 8; hops++)
            {
                var definer = Open(assembly, id);
                if (definer.Find(id.FullName) is { } found)
                {
                    return _found[id] = found;
                }

                assembly = definer.MovedTo(id.FullName) ?? throw new UnreadableCodeException($"{id} was not found in {assembly}");
            }

            throw new UnreadableCodeException($"{id} moves from assembly to assembly");
        }
    }

    private AssemblyReader Open(string assembly, TypeId wanted)
    {
        if (_open.TryGetValue(assembly, out var open))
        {
            return open;
        }

        return _paths.TryGetValue(assembly, out var path) && !TypeCatalog.IsDocRelay(assembly)
            ? _open[assembly] = AssemblyReader.Open(path)
            : throw new UnreadableCodeException($"{assembly}, which defines {wanted}, was not found");
    }
}

/// <summary>
/// Answers what a type is and what it derives from: DocRelay types from the assemblies that were read, all others from <see cref="PlatformTypes"/>.
/// Nothing is decided from a name (design §4.2).
/// </summary>
internal sealed class TypeCatalog
{
    private readonly Dictionary<TypeId, TypeModel> _read;
    private readonly PlatformTypes _platform;

    /// <param name="assemblies">Everything that was read. A reference into another DocRelay assembly is an error.</param>
    /// <param name="platform">All other types.</param>
    public TypeCatalog(IReadOnlyCollection<AssemblyModel> assemblies, PlatformTypes platform)
    {
        _read = assemblies.SelectMany(static a => a.Types).ToDictionary(static t => t.Id);
        _platform = platform;
        foreach (var assembly in assemblies)
        {
            var unread = assembly.ForeignTypes.Where(t => IsDocRelay(t.Assembly) && !_read.ContainsKey(t)).Select(static t => $"{t} of {t.Assembly}").ToList();
            if (unread.Count > 0)
            {
                throw new UnreadableCodeException($"{assembly} names {string.Join(", ", unread.Order(StringComparer.Ordinal))}, which was not read");
            }
        }
    }

    public static bool IsDocRelay(string assembly) => assembly.StartsWith("DocRelay.", StringComparison.Ordinal);

    /// <summary>A type of the assemblies that were read, or null for a framework or package type.</summary>
    public TypeModel? Read(TypeId id) => _read.GetValueOrDefault(id);

    public TypeKind KindOf(TypeUse type) => type.Core is { NamesDefinition: true } named ? KindOf(named.Id) : TypeKind.None;

    public TypeKind KindOf(TypeId id) => Read(id) is { } type ? AssemblyReader.KindOf(type.FullName, type.Flags, type.BaseType?.Id.FullName) : _platform.Find(id).Kind;

    /// <summary>Whether a type is another one, implements it or derives from it, over any number of steps. Framework types match by full name.</summary>
    public bool Derives(TypeModel type, TypeId from) => Parents(type.Id).Any(p => Same(p, from) || Derives(p, from));

    public bool Derives(TypeModel type, string fromFrameworkType) => Derives(type, new TypeId("", fromFrameworkType));

    /// <summary>Whether a type is a framework type, implements it or derives from it.</summary>
    public bool Is(TypeUse type, string frameworkType) =>
        type.Core is { NamesDefinition: true } named && (Same(named.Id, new TypeId("", frameworkType)) || Derives(named.Id, new TypeId("", frameworkType)));

    /// <summary>Every type that a type implements or derives from, over any number of steps.</summary>
    public IEnumerable<TypeId> Ancestors(TypeModel type)
    {
        var seen = new HashSet<TypeId>();
        var pending = new Queue<TypeId>(Parents(type.Id));
        while (pending.TryDequeue(out var next))
        {
            if (seen.Add(next))
            {
                yield return next;
                foreach (var parent in Parents(next))
                {
                    pending.Enqueue(parent);
                }
            }
        }
    }

    private bool Derives(TypeId type, TypeId from) => type.FullName != "System.Object" && Parents(type).Any(p => Same(p, from) || Derives(p, from));

    private static bool Same(TypeId type, TypeId target) => type == target || (!IsDocRelay(type.Assembly) && !IsDocRelay(target.Assembly) && type.FullName == target.FullName);

    private IEnumerable<TypeId> Parents(TypeId id) => Read(id) is { } type
        ? type.BaseType is { } b ? type.Interfaces.Select(static i => i.Id).Append(b.Id) : type.Interfaces.Select(static i => i.Id)
        : _platform.Find(id).Parents;
}
