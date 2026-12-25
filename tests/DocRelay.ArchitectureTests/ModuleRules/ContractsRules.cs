using System.Reflection;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// ARCH-C7: a Contracts assembly holds no behaviour that could forward a call, and nobody outside can derive from its types (ADR-019 §2.4, Amendment
/// A2.3). It runs on every compiled Contracts assembly, on every type in it, nested, non-public and generated ones included. The numbers are those of
/// §2.4. What the rule cannot judge is refused: a type parameter can stand for a delegate or an interface, and a call of a member that an interface
/// inherits from outside would name no port.
/// </summary>
internal static class ContractsRules
{
    private const string Generated = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";
    private const string Embedded = "Microsoft.CodeAnalysis.EmbeddedAttribute";
    private const string Details = "<PrivateImplementationDetails>";
    private const string SingleElementList = "<>z__ReadOnlySingleElementList`1";
    private const string Interface = "or contains an interface (4)";
    private const string AnyType = "which can stand for a delegate or an interface (2, 4)";

    /// <summary>What the compiler itself may add, by exact name.</summary>
    private static readonly HashSet<string> Synthesized = new(StringComparer.Ordinal)
    {
        "<>z__ReadOnlyArray`1", SingleElementList, "<>z__ReadOnlyList`1", Details, Embedded, "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute", "System.Runtime.CompilerServices.NullablePublicOnlyAttribute", "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
    };

    public static List<string> Violations(CompiledSolution solution) =>
        [.. solution.Assemblies.Where(a => solution.IsContracts(a.Name)).SelectMany(a => Violations(solution, a)).Order(StringComparer.Ordinal)];

    public static IEnumerable<string> Violations(CompiledSolution solution, AssemblyModel contracts)
    {
        if (contracts.GlobalMembers > 0)
        {
            yield return $"{contracts}: <Module> declares a member (1)";
        }

        var module = solution.ModuleOf(contracts.Name);
        foreach (var friend in contracts.Friends.Select(static f => f.Split(',')[0]).Where(f => !f.EndsWith("Tests", StringComparison.Ordinal) && solution.ModuleOf(f) != module))
        {
            yield return $"{contracts}: opens its internals to {friend} (6)";
        }

        foreach (var type in contracts.Types)
        {
            foreach (var violation in !IsSynthesizedName(type) ? OfType(solution, type)
                : HasSynthesizedShape(solution, type) ? []
                : ["has the name of a compiler type, but another shape (7)"])
            {
                yield return $"{type}: {violation}";
            }
        }
    }

    // ---------- (7) types of the compiler ----------

    private static bool IsSynthesizedName(TypeModel type) => Synthesized.Contains(type.FullName) || (type.DeclaringType is { } outer && Synthesized.Contains(outer.FullName));

    private static bool HasSynthesizedShape(CompiledSolution solution, TypeModel type) =>
        (type.IsMarkedGenerated || type.Attributes.Contains(Embedded) || (IsPartOfSynthesized(type) && HasSynthesizedShape(solution, type.DeclaringType!)))
        && (type.Flags & TypeAttributes.VisibilityMask) is not (TypeAttributes.Public or TypeAttributes.NestedPublic) && type.IsSealed
        && !type.Fields.Any(f => f.IsStatic && solution.Catalog.KindOf(f.Type) is TypeKind.Object or TypeKind.Delegate or TypeKind.Interface);

    /// <summary>The nested types that the compiler writes without a mark of their own.</summary>
    private static bool IsPartOfSynthesized(TypeModel type) => type.DeclaringType?.FullName switch
    {
        Details => type.Name.StartsWith("__StaticArrayInit", StringComparison.Ordinal),
        SingleElementList => type.Name == "Enumerator",
        _ => false,
    };

    // ---------- (1) to (5) types of the module ----------

    private static IEnumerable<string> OfType(CompiledSolution solution, TypeModel type)
    {
        if (!type.IsSealed && !type.IsInterface && !IsClosedHierarchy(solution, type))
        {
            yield return "can be derived from outside (5)";
        }

        foreach (var field in type.Fields.Where(f => f.IsStatic && !f.IsLiteral && !(f.IsReadOnly && IsConstantLike(solution, type, f.Type))))
        {
            yield return $"static field {field.Name} of {field.Type} (1)";
        }

        foreach (var property in type.Properties.Where(p => p.IsStatic && !IsAnchor(type, p) && (p.HasSetter || !IsConstantLike(solution, type, p.Type))))
        {
            yield return $"static property {property.Name} of {property.Type} (1)";
        }

        if (type.Events > 0)
        {
            yield return "declares an event (2)";
        }

        if (type.FullName.Contains('`'))
        {
            yield return $"has a type parameter, {AnyType}";
        }

        foreach (var inherited in type.Interfaces.Where(i => type.IsInterface && i.Id.Assembly != type.Assembly.Name))
        {
            yield return $"inherits from {inherited}, whose members no check sees as members of a port (§2.6)";
        }

        foreach (var field in type.Fields.Where(static f => !f.IsStatic))
        {
            foreach (var kind in Prohibited(solution, field.Type))
            {
                yield return $"field {field.Name} of {field.Type} is {kind}";
            }
        }

        foreach (var violation in type.Methods.SelectMany(m => OfMethod(solution, type, m)))
        {
            yield return violation;
        }
    }

    private static IEnumerable<string> OfMethod(CompiledSolution solution, TypeModel type, MethodModel method)
    {
        // Equals(object), EqualityContract, PrintMembers and the operators of a record, as the compiler writes them.
        var ofRecord = method.Attributes.Contains(Generated) && method.Name is "Equals" or "get_EqualityContract" or "PrintMembers" or "op_Equality" or "op_Inequality";
        var ofObject = method.IsOverride && method.Name is "ToString" or "Equals" or "GetHashCode";
        var isStaticGetter = method.IsStatic && method.Flags.HasFlag(MethodAttributes.SpecialName) && method.Name.StartsWith("get_", StringComparison.Ordinal);
        if (method.IsStatic && !isStaticGetter && !ofRecord && method.Name != ".cctor")
        {
            yield return $"static method {method.Name} (1)";
        }

        if (type.IsInterface && !method.IsAbstract)
        {
            yield return $"interface method {method.Name} has a body (3)";
        }

        if (method.Signature.GenericParameterCount > 0)
        {
            yield return $"method {method.Name} has a type parameter, {AnyType}";
        }

        foreach (var parameter in method.Signature.ParameterTypes)
        {
            foreach (var kind in Prohibited(solution, parameter).Where(k => k == Interface || (!ofRecord && !ofObject)))
            {
                yield return $"parameter {parameter} of {method.Name} is {kind}";
            }
        }

        // A task may be returned, but its argument is checked like everything else. A static getter is judged with its property.
        foreach (var kind in isStaticGetter ? [] : Prohibited(solution, method.Signature.ReturnType).Where(k => k == Interface || !ofRecord))
        {
            yield return $"result {method.Signature.ReturnType} of {method.Name} is {kind}";
        }
    }

    /// <summary>Rules (2) and (4), for the type itself, every element type and every type argument.</summary>
    private static IEnumerable<string> Prohibited(CompiledSolution solution, TypeUse type) =>
        type.Definitions().Select(solution.Catalog.KindOf).Distinct().Select(static kind => kind switch
        {
            TypeKind.Object => "or contains object (2)",
            TypeKind.Delegate => "or contains a delegate (2)",
            TypeKind.Interface => Interface,
            _ => null,
        }).OfType<string>();

    /// <summary>A primitive, a string, an enum, the sealed type itself, or a read-only list of a sealed type of the same Contracts.</summary>
    private static bool IsConstantLike(CompiledSolution solution, TypeModel type, TypeUse value) =>
        (value.Shape == TypeShape.Primitive && value.Id.FullName != "System.Object")
        || solution.Catalog.KindOf(value) == TypeKind.Enum
        || (value.Id == type.Id && type.IsSealed)
        || (value is { Id.FullName: "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.IReadOnlyCollection`1", Parts: [var item] }
            && solution.Catalog.Read(item.Id) is { IsSealed: true } sealedType && sealedType.Assembly == type.Assembly);

    /// <summary>The single named exception: <c>AssemblyReference.Assembly</c>, the anchor of every assembly.</summary>
    private static bool IsAnchor(TypeModel type, PropertyModel property) => type.Name == "AssemblyReference" && property is { Name: "Assembly", HasSetter: false };

    /// <summary>§2.3: an abstract type whose subtypes are all sealed and stand in the same Contracts.</summary>
    public static bool IsClosedHierarchy(CompiledSolution solution, TypeModel type)
    {
        var subtypes = solution.Types.Where(t => solution.Catalog.Derives(t, type.Id)).ToList();
        return type.IsAbstract && subtypes.Count > 0 && subtypes.All(t => t.IsSealed && t.Assembly == type.Assembly);
    }
}
