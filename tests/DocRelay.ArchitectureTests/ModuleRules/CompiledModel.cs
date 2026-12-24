using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>A type definition: the assembly that a reference names, and the full name. Nested types are joined with '+'.</summary>
internal readonly record struct TypeId(string Assembly, string FullName)
{
    /// <summary>What an array, a pointer or a type parameter has in the place of a definition.</summary>
    public static TypeId None { get; } = new("", "");

    public static TypeId Of(Type type) => new(type.Assembly.GetName().Name!, (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName!);

    public override string ToString() => FullName;
}

internal enum TypeShape
{
    Definition,
    Primitive,
    Constructed,
    Parameter,
    Array,
    Reference,
    Pointer,
    Pinned,
    Modified,
    FunctionPointer,
}

/// <summary>
/// A type as a signature writes it. <see cref="Text"/> is the position of a type parameter or the rank of an array. Two of them are compared by their
/// text.
/// </summary>
internal sealed record TypeUse(TypeShape Shape, TypeId Id, string Text, ImmutableArray<TypeUse> Parts)
{
    public static TypeUse Definition(TypeId id) => new(TypeShape.Definition, id, "", []);

    /// <summary>The type behind a modifier (<c>volatile</c>, <c>in</c>, <c>init</c>) or a pinned local: only that one is judged.</summary>
    public TypeUse Core => Shape is TypeShape.Modified or TypeShape.Pinned ? Parts[0].Core : this;

    public bool NamesDefinition => Shape is TypeShape.Definition or TypeShape.Primitive or TypeShape.Constructed;

    /// <summary>Every type definition in this type, the outermost first.</summary>
    public IEnumerable<TypeId> Definitions()
    {
        if (NamesDefinition)
        {
            yield return Id;
        }

        foreach (var id in Parts.SelectMany(static p => p.Definitions()))
        {
            yield return id;
        }
    }

    public override string ToString() => Shape switch
    {
        TypeShape.Constructed => $"{Id}<{string.Join(",", Parts)}>",
        TypeShape.Parameter => Text,
        TypeShape.Array => $"{Parts[0]}[{Text}]",
        TypeShape.Reference => $"ref {Parts[0]}",
        TypeShape.Pointer => $"{Parts[0]}*",
        TypeShape.Pinned or TypeShape.Modified => Parts[0].ToString(),
        TypeShape.FunctionPointer => $"fn({string.Join(",", Parts)})",
        _ => Id.FullName,
    };
}

/// <summary>
/// One place where code names a type. <see cref="Member"/> is set when an instruction names a member of that type, and
/// <see cref="Offset"/> when the place is an instruction.
/// </summary>
internal sealed record Mention(TypeId Type, string Form, string? Member = null, int Offset = -1);

/// <summary>A method or field that an instruction names. A field has no signature.</summary>
internal sealed class MemberUse(TypeUse declaringType, string name, MethodSignature<TypeUse>? signature, ImmutableArray<TypeUse> typeArguments)
{
    private string? _key;

    public TypeUse DeclaringType => declaringType;

    public string Name => name;

    public MethodSignature<TypeUse>? Signature => signature;

    /// <summary>The type arguments that a call gives to a generic method.</summary>
    public ImmutableArray<TypeUse> TypeArguments => typeArguments;

    /// <summary>The full name of the declaring type, or how a signature writes it (a member of an array).</summary>
    public string Owner { get; } = declaringType.NamesDefinition ? declaringType.Id.FullName : declaringType.ToString();

    /// <summary>The method as a registry entry writes it (<see cref="MethodModel.Key"/>); a field without a signature.</summary>
    public string Key => _key ??= signature is { } s ? MethodModel.KeyOf(Owner, name, s) : $"{Owner}.{name}";
}

/// <summary>One instruction. Two of them are never equal: a set of instructions is a set of places.</summary>
internal sealed class Instruction(int offset, OpCode code, long value, string? text, MemberUse? member, ImmutableArray<int> targets)
{
    public int Offset => offset;

    public OpCode Code => code;

    /// <summary>The name of the instruction without its short form.</summary>
    public string Name { get; } = code.Name!.EndsWith(".s", StringComparison.Ordinal) ? code.Name[..^2] : code.Name;

    /// <summary>A number: a constant, or the index of a variable.</summary>
    public long Value => value;

    public string? Text => text;

    public MemberUse? Member => member;

    /// <summary>The offsets that it can jump to.</summary>
    public ImmutableArray<int> Targets => targets;

    /// <summary>It names a method: a call, a new object, a delegate or a token.</summary>
    public bool NamesMethod => Member?.Signature is not null && Name is "call" or "callvirt" or "newobj" or "ldftn" or "ldvirtftn" or "ldtoken";
}

internal sealed record ProtectedRegion(ExceptionRegionKind Kind, int TryStart, int TryEnd, int HandlerStart, int HandlerEnd, int FilterStart)
{
    public bool Protects(Instruction i) => i.Offset >= TryStart && i.Offset < TryEnd;

    public bool Handles(Instruction i) => i.Offset >= HandlerStart && i.Offset < HandlerEnd;
}

internal sealed class MethodModel
{
    private string? _key;

    public required TypeModel Type { get; init; }

    public required string Name { get; init; }

    public required MethodAttributes Flags { get; init; }

    public required MethodSignature<TypeUse> Signature { get; init; }

    public List<Mention> Mentions { get; } = [];

    public List<Instruction> Body { get; } = [];

    public List<ProtectedRegion> Regions { get; } = [];

    public List<string> Attributes { get; } = [];

    public bool IsStatic => Flags.HasFlag(MethodAttributes.Static);

    public bool IsAbstract => Flags.HasFlag(MethodAttributes.Abstract);

    public bool IsVirtual => Flags.HasFlag(MethodAttributes.Virtual);

    /// <summary>Replaces an inherited method; a new slot does not.</summary>
    public bool IsOverride => IsVirtual && !Flags.HasFlag(MethodAttributes.NewSlot);

    public MethodAttributes Access => Flags & MethodAttributes.MemberAccessMask;

    /// <summary>
    /// How a registry entry writes a method: declaring type, name, number of type parameters, parameter types and result. An overload is another method.
    /// </summary>
    public string Key => _key ??= KeyOf(Type.FullName, Name, Signature);

    public static string KeyOf(string type, string name, MethodSignature<TypeUse> signature) =>
        $"{type}.{name}{(signature.GenericParameterCount > 0 ? "`" + signature.GenericParameterCount : "")}({string.Join(",", signature.ParameterTypes)}):{signature.ReturnType}";

    public override string ToString() => $"{Type.FullName}.{Name}";
}

internal sealed record FieldModel(string Name, TypeUse Type, FieldAttributes Flags, object? Constant, IReadOnlyList<string> Attributes, IReadOnlyList<string> GeneratedBy)
{
    public bool IsStatic => Flags.HasFlag(FieldAttributes.Static);

    public bool IsLiteral => Flags.HasFlag(FieldAttributes.Literal);

    public bool IsReadOnly => Flags.HasFlag(FieldAttributes.InitOnly);
}

internal sealed record PropertyModel(string Name, TypeUse Type, bool IsStatic, bool HasSetter);

/// <summary>An explicit implementation: the member of the interface it stands for, and the method that does the work.</summary>
internal sealed record ExplicitImplementation(TypeUse Interface, string Name, string Parameters, MethodModel Body);

internal sealed class TypeModel
{
    public required AssemblyModel Assembly { get; init; }

    public required string FullName { get; init; }

    public required string Name { get; init; }

    public required TypeAttributes Flags { get; init; }

    public TypeModel? DeclaringType { get; set; }

    public TypeUse? BaseType { get; set; }

    public List<TypeUse> Interfaces { get; } = [];

    public List<ExplicitImplementation> Explicit { get; } = [];

    public List<MethodModel> Methods { get; } = [];

    public List<FieldModel> Fields { get; } = [];

    public List<PropertyModel> Properties { get; } = [];

    public int Events { get; set; }

    public List<string> Attributes { get; } = [];

    /// <summary>What the type itself names, outside its methods: base types, fields, constraints and attributes.</summary>
    public List<Mention> OwnMentions { get; } = [];

    public TypeId Id => new(Assembly.Name, FullName);

    public bool IsInterface => Flags.HasFlag(TypeAttributes.Interface);

    public bool IsSealed => Flags.HasFlag(TypeAttributes.Sealed);

    public bool IsAbstract => Flags.HasFlag(TypeAttributes.Abstract);

    public bool IsValueType => BaseType is { } b && b.Id.FullName is "System.ValueType" or "System.Enum";

    public bool IsMarkedGenerated => Attributes.Contains("System.Runtime.CompilerServices.CompilerGeneratedAttribute");

    /// <summary>A nested type that the compiler made: no source code can write a name that starts with '&lt;'. The attribute proves nothing.</summary>
    public bool IsMadeByCompiler => DeclaringType is not null && Name.StartsWith('<');

    /// <summary>The type in the source that this type belongs to.</summary>
    public TypeModel Source
    {
        get
        {
            var type = this;
            while (type.IsMadeByCompiler)
            {
                type = type.DeclaringType!;
            }

            return type;
        }
    }

    public IEnumerable<Mention> Mentions => OwnMentions.Concat(Methods.SelectMany(static m => m.Mentions));

    public override string ToString() => FullName;
}

/// <summary>
/// One compiled assembly as plain data. The rules only read it. Only tests change it, to make facts of a whole assembly that no source can write
/// (a foreign friend, a method that is missing), and they read their own copy for that.
/// </summary>
internal sealed class AssemblyModel
{
    public required string Name { get; init; }

    public List<TypeModel> Types { get; } = [];

    /// <summary>The assemblies in its reference table.</summary>
    public List<string> References { get; } = [];

    /// <summary>Every type of another assembly that it names in any way.</summary>
    public HashSet<TypeId> ForeignTypes { get; } = [];

    /// <summary>Who may use its internals.</summary>
    public List<string> Friends { get; } = [];

    /// <summary>What attributes of the assembly itself name.</summary>
    public List<Mention> OwnMentions { get; } = [];

    /// <summary>Members of the type <c>&lt;Module&gt;</c>, for example a module initializer.</summary>
    public int GlobalMembers { get; set; }

    /// <summary>The same assembly with some of its types only.</summary>
    public AssemblyModel With(IEnumerable<TypeModel> types)
    {
        var part = new AssemblyModel { Name = Name, GlobalMembers = GlobalMembers };
        part.Types.AddRange(types);
        part.References.AddRange(References);
        part.ForeignTypes.UnionWith(part.Types.SelectMany(static t => t.Mentions).Concat(OwnMentions).Select(static m => m.Type).Where(ForeignTypes.Contains));
        part.Friends.AddRange(Friends);
        part.OwnMentions.AddRange(OwnMentions);
        return part;
    }

    public override string ToString() => Name;
}
