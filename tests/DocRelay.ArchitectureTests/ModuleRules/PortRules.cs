using System.Text.RegularExpressions;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>What the closure of one port implementation may name.</summary>
internal sealed record PortLimits
{
    /// <summary>
    /// The BuildingBlocks and SharedKernel types of ADR-019 §2.5.3 (2) with Amendment A1. Everything else of them is refused, a new type included. A
    /// new row is a reviewed change of the ADR's enforcement.
    /// </summary>
    public static IReadOnlySet<TypeId> AllowList { get; } = new[]
    {
        typeof(Result<>), typeof(Error), typeof(FieldError), typeof(ErrorCodes), typeof(FieldErrorCodes),
        typeof(ITenantUnitOfWork), typeof(IControlPlaneTransaction), typeof(ControlPlaneTransactionOptions), typeof(IControlPlaneContext), typeof(TransactionOutcome), typeof(TransactionOutcome<>),
        typeof(TenantTransactionExtensions), typeof(IWorkspaceScope),
        typeof(ICurrentActor), typeof(ActorAudience),
        typeof(ModuleDbContext), typeof(ModuleDbContextOptions), typeof(TenantDbContext), typeof(ITenantRow), typeof(TenantSql), typeof(DatabaseRoles),
        typeof(EntityTag), typeof(Precondition), typeof(Page<>), typeof(PageRequest), typeof(KeysetPosition),
        typeof(IJobScheduler), typeof(ModuleJobType), typeof(JobLane), typeof(ExternalOutcomePolicy),
        typeof(SharedKernel.AssemblyReference),
    }.Select(TypeId.Of).ToHashSet();

    public IReadOnlySet<TypeId> Allowed { get; init; } = AllowList;

    /// <summary>Rule (1): the other members of the component. Their interfaces are refused.</summary>
    public IReadOnlyCollection<string> OtherMembers { get; init; } = [];

    /// <summary>
    /// N01's design for Automation's port: no type of another module at all, and no static field of an interface type, not even an immutable set.
    /// </summary>
    public bool IsClosedToModules { get; init; }
}

/// <summary>
/// ARCH-C5: who may implement a port, and what the closure of an implementation may name (ADR-019 §2.5, Amendments A1 and A2.2). One closure rule
/// holds for every implementation of an interface that a module declares in its Contracts, whether another module uses it or not.
/// </summary>
internal static partial class PortRules
{
    private const string Provider = "System.IServiceProvider";

    /// <summary>Everything that ARCH-C5 finds. <paramref name="component"/> holds the members of a registered component, for rule (1).</summary>
    public static List<string> Violations(CompiledSolution solution, IReadOnlyCollection<string>? component = null) =>
    [
        .. ForeignImplementations(solution),
        .. SaveOverrides(solution),
        .. Implementations(solution).SelectMany(i => Violations(solution, i, new PortLimits
        {
            OtherMembers = component?.Contains(solution.ModuleOf(i)!) == true ? [.. component.Where(m => m != solution.ModuleOf(i))] : [],
        })).Distinct(),
    ];

    /// <summary>Every class that implements an interface of its own module's Contracts, also through a base class.</summary>
    public static IEnumerable<TypeModel> Implementations(CompiledSolution solution)
    {
        var ports = solution.Ports.Select(static p => p.Id).ToHashSet();
        return solution.Types.Where(t => !t.IsInterface && solution.ModuleOf(t) is { } module
            && solution.Catalog.Ancestors(t).Any(a => ports.Contains(a) && solution.ModuleOf(a.Assembly) == module));
    }

    /// <summary>
    /// §2.5.1: no type outside a module implements an interface of its Contracts or derives from a type of them. That would hide a call from the
    /// module graph.
    /// </summary>
    public static IEnumerable<string> ForeignImplementations(CompiledSolution solution) =>
        from type in solution.Types
        from ancestor in solution.Catalog.Ancestors(type)
        where solution.IsContracts(ancestor.Assembly) && solution.ModuleOf(ancestor.Assembly) != solution.ModuleOf(type)
        select $"{type} implements or derives from {ancestor}, which only {solution.ModuleOf(ancestor.Assembly)} may";

    /// <summary>§2.5.5: the control-plane executor saves every module's context, so a context of a module must not run module code there.</summary>
    public static IEnumerable<string> SaveOverrides(CompiledSolution solution) =>
        from type in solution.Types
        where solution.ModuleOf(type) is not null && solution.Catalog.Derives(type, TypeId.Of(typeof(ModuleDbContext)))
        from method in type.Methods
        where method.IsOverride && method.Name is "SaveChanges" or "SaveChangesAsync"
        select $"{type} overrides {method.Name}({string.Join(", ", method.Signature.ParameterTypes)})";

    /// <summary>
    /// §2.5.2: the types that a port implementation can lead to without leaving its module. That is every own type named in any form, the types
    /// around and inside it that belong to it, every own implementation of a DocRelay abstraction that is named, and what EF Core or the options
    /// system runs around the data access without being named.
    /// </summary>
    public static HashSet<TypeModel> Closure(CompiledSolution solution, TypeModel root, Func<TypeModel, bool>? isOwn = null)
    {
        isOwn ??= t => solution.ModuleOf(t) == solution.ModuleOf(root);
        var own = solution.Types.Where(isOwn).ToHashSet();
        var generated = own.Where(static t => t.IsMadeByCompiler || (t.DeclaringType is not null && t.IsMarkedGenerated)).ToLookup(static t => t.DeclaringType!);
        var closure = new HashSet<TypeModel>();
        var pending = new Queue<TypeModel>([root, .. own.Where(t => RunsAroundDataAccess(solution.Catalog, t))]);
        while (pending.TryDequeue(out var type))
        {
            if (!own.Contains(type) || !closure.Add(type))
            {
                continue;
            }

            foreach (var next in generated[type].Concat(type.DeclaringType is { } outer ? [outer] : []))
            {
                pending.Enqueue(next);
            }

            foreach (var named in type.Mentions.Select(static m => m.Type).Distinct().Select(solution.Catalog.Read).OfType<TypeModel>())
            {
                pending.Enqueue(named);
                foreach (var implementation in named.IsSealed ? [] : own.Where(t => t != named && solution.Catalog.Derives(t, named.Id)))
                {
                    pending.Enqueue(implementation);
                }
            }
        }

        return closure;
    }

    /// <summary>What the closure of one implementation names although §2.5.3 forbids it, and the factories that build a type of it.</summary>
    public static List<string> Violations(CompiledSolution solution, TypeModel root, PortLimits limits, Func<TypeModel, bool>? isOwn = null)
    {
        isOwn ??= t => solution.ModuleOf(t) == solution.ModuleOf(root);
        var closure = Closure(solution, root, isOwn);
        var found = new SortedSet<string>(Factories(solution, closure), StringComparer.Ordinal);
        foreach (var type in closure)
        {
            foreach (var mention in type.Mentions)
            {
                if (Forbidden(solution, mention, limits, isOwn) is { } why)
                {
                    found.Add($"{type} {why}");
                }
            }

            foreach (var field in type.Fields.Where(f => f.IsStatic && !f.IsLiteral && HoldsForeignCode(solution.Catalog, type, f, limits)))
            {
                found.Add($"{type}.{field.Name} is a static holder of {ShortName(field.Type.Core.Id)}");
            }
        }

        return [.. found];
    }

    /// <summary>Whether a type is one of the five through which N01's check recognises service location.</summary>
    public static bool IsN01Locator(TypeId type) => type.FullName is Provider or "Microsoft.Extensions.DependencyInjection.IServiceScopeFactory" or "Microsoft.Extensions.DependencyInjection.IServiceScope"
        or "Microsoft.Extensions.DependencyInjection.ActivatorUtilities" or "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";

    /// <summary>
    /// Any method outside the closure, hosts included, that takes a service provider and names a type of the closure: it builds that type with
    /// whatever it wants.
    /// </summary>
    private static IEnumerable<string> Factories(CompiledSolution solution, HashSet<TypeModel> closure) =>
        from type in solution.Types
        where !closure.Contains(type)
        from method in type.Methods
        where method.Signature.ParameterTypes.Any(static p => p.Core.Id.FullName == Provider)
        from named in method.Mentions.Select(m => solution.Catalog.Read(m.Type)).OfType<TypeModel>().Where(closure.Contains).Distinct()
        select $"{method} is a factory: it takes a service provider and names {named}";

    private static bool RunsAroundDataAccess(TypeCatalog catalog, TypeModel type) => !type.IsInterface
        && (catalog.Derives(type, "Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor") || catalog.Derives(type, "Microsoft.Extensions.Options.IValidateOptions`1"));

    private static string? Forbidden(CompiledSolution solution, Mention mention, PortLimits limits, Func<TypeModel, bool> isOwn)
    {
        var (type, name) = (mention.Type.FullName, ShortName(mention.Type));
        if (type == Provider || type.StartsWith("Microsoft.Extensions.DependencyInjection.", StringComparison.Ordinal))
        {
            return $"locates services ({name})"; // (3)
        }

        if (BuildsCode(type))
        {
            return $"binds or builds code at run time ({name})"; // (4)
        }

        if (mention.Member is { } member && Invokes(type, member))
        {
            return $"invokes through {name}.{member}"; // (4)
        }

        if (solution.Catalog.Read(mention.Type) is not { } named || isOwn(named))
        {
            return null;
        }

        if (solution.ModuleOf(named) is { } module)
        {
            return limits.IsClosedToModules || (named.IsInterface && limits.OtherMembers.Contains(module)) ? $"references {type}" : null; // (1)
        }

        return limits.Allowed.Contains(named.Id) ? null : $"references {type}"; // (2)
    }

    private static bool BuildsCode(string type) => type.StartsWith("System.Reflection.Emit.", StringComparison.Ordinal)
        || type.StartsWith("Microsoft.CSharp.RuntimeBinder.", StringComparison.Ordinal)
        || type.StartsWith("System.Runtime.CompilerServices.CallSite", StringComparison.Ordinal)
        || type is "System.Reflection.MethodInvoker" or "System.Reflection.ConstructorInvoker" or "System.Runtime.CompilerServices.UnsafeAccessorAttribute";

    /// <summary>§2.5.3 (4) and Amendment A2.2. Building an expression tree is allowed, compiling it is not.</summary>
    private static bool Invokes(string type, string member) => type switch
    {
        "System.Reflection.MethodBase" or "System.Reflection.ConstructorInfo" => member == "Invoke",
        "System.Reflection.MethodInfo" => member is "Invoke" or "CreateDelegate",
        "System.Reflection.PropertyInfo" => member is "GetValue" or "SetValue",
        "System.Type" => member is "InvokeMember" or "GetType",
        "System.Activator" => member.StartsWith("CreateInstance", StringComparison.Ordinal),
        "System.Linq.Expressions.LambdaExpression" or "System.Linq.Expressions.Expression`1" => member == "Compile",
        "System.Delegate" => member is "DynamicInvoke" or "CreateDelegate",
        "System.Reflection.Assembly" => member == "GetType" || member.StartsWith("Load", StringComparison.Ordinal),
        "System.Reflection.DispatchProxy" => member.StartsWith("Create", StringComparison.Ordinal),
        "System.Runtime.InteropServices.Marshal" => member == "GetDelegateForFunctionPointer",
        "System.RuntimeMethodHandle" => member == "GetFunctionPointer",
        "System.AppContext" => member == "GetData",
        _ => false,
    };

    /// <summary>
    /// §2.5.3 (5): a static field that can hold code of somebody else. The compiler's caches of delegates, generated logging and immutable sets of
    /// simple values cannot.
    /// </summary>
    private static bool HoldsForeignCode(TypeCatalog catalog, TypeModel type, FieldModel field, PortLimits limits) => catalog.KindOf(field.Type) switch
    {
        TypeKind.Object => true,
        TypeKind.Delegate => !IsCompilerCache(type, field) && !(field.IsReadOnly && field.GeneratedBy.Contains("Microsoft.Extensions.Logging.Generators")),
        TypeKind.Interface => limits.IsClosedToModules || !(field.IsReadOnly && field.Type.Core.Id.FullName is "System.Collections.Generic.IReadOnlySet`1"
            or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.IReadOnlyCollection`1" or "System.Collections.Generic.IReadOnlyDictionary`2"
            && field.Type.Core.Parts.All(p => IsSimple(catalog, p))),
        _ => false,
    };

    private static bool IsSimple(TypeCatalog catalog, TypeUse type) =>
        (type.Shape == TypeShape.Primitive && type.Id.FullName != "System.Object") || catalog.KindOf(type) == TypeKind.Enum;

    private static bool IsCompilerCache(TypeModel type, FieldModel field) => type.DeclaringType is not null && type.IsMarkedGenerated
        && ((type.Name == "<>c" && field.Name.StartsWith("<>9__", StringComparison.Ordinal)) || (type.Name == "<>O" && NumberedCache().IsMatch(field.Name)));

    private static string ShortName(TypeId type) => type.FullName[(type.FullName.LastIndexOfAny(['.', '+']) + 1)..];

    [GeneratedRegex(@"^<\d+>__")]
    private static partial Regex NumberedCache();
}
