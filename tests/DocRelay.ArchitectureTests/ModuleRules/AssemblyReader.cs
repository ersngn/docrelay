using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>Something in an assembly could not be read. The rules never skip such a place.</summary>
internal sealed class UnreadableCodeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Turns a compiled assembly into an <see cref="AssemblyModel"/> (ADR-019 §3, design §4.2): every signature, attribute, local, handler and operand of the IL.
/// It uses System.Reflection.Metadata only, loads no assembly, keeps nothing between calls, and throws at whatever it does not understand.
/// </summary>
internal sealed class AssemblyReader : ISignatureTypeProvider<TypeUse, object?>
{
    private static readonly FrozenDictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(static f => (OpCode)f.GetValue(null)!).ToFrozenDictionary(static o => o.Value);

    private readonly PEReader _image;
    private readonly MetadataReader _metadata;
    private readonly AssemblyModel _assembly;
    private readonly Dictionary<EntityHandle, TypeUse> _types = [];
    private int _attributes;
    private Dictionary<string, TypeDefinitionHandle>? _byName;
    private Dictionary<string, string>? _moved;

    private AssemblyReader(PEReader image)
    {
        _image = image;
        _metadata = image.GetMetadataReader();
        _assembly = new AssemblyModel { Name = _metadata.GetString(_metadata.GetAssemblyDefinition().Name) };
    }

    public static AssemblyModel Read(string path) => Read(ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(path)));

    public static AssemblyModel Read(ImmutableArray<byte> image)
    {
        using var pe = new PEReader(image);
        return new AssemblyReader(pe).ReadAssembly();
    }

    private AssemblyModel ReadAssembly()
    {
        _assembly.References.AddRange(_metadata.AssemblyReferences.Select(h => _metadata.GetString(_metadata.GetAssemblyReference(h).Name)));
        foreach (var handle in _metadata.TypeReferences)
        {
            _assembly.ForeignTypes.Add(IdOf(handle));
        }

        foreach (var attribute in _metadata.GetAssemblyDefinition().GetCustomAttributes().Select(_metadata.GetCustomAttribute))
        {
            if (AttributeType(attribute).FullName == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
            {
                _assembly.Friends.Add(FirstText(attribute));
            }
        }

        ReadAttributes(_metadata.GetAssemblyDefinition().GetCustomAttributes(), _assembly.OwnMentions);
        ReadAttributes(_metadata.GetModuleDefinition().GetCustomAttributes(), _assembly.OwnMentions);

        var types = new Dictionary<TypeDefinitionHandle, TypeModel>();
        foreach (var handle in _metadata.TypeDefinitions)
        {
            var definition = _metadata.GetTypeDefinition(handle);
            if (IsGlobal(handle))
            {
                // <Module> is not a type in the sense of the rules while it declares nothing (Amendment A2.3).
                _assembly.GlobalMembers = definition.GetMethods().Count + definition.GetFields().Count;
                ReadGlobalAttributes(definition);
                continue;
            }

            types[handle] = new TypeModel
            {
                Assembly = _assembly, FullName = IdOf(handle).FullName, Name = _metadata.GetString(definition.Name), Flags = definition.Attributes,
            };
            _assembly.Types.Add(types[handle]);
        }

        foreach (var (handle, type) in types)
        {
            At(type.FullName, () => ReadType(type, _metadata.GetTypeDefinition(handle), types));
        }

        if (_attributes != _metadata.CustomAttributes.Count)
        {
            throw new UnreadableCodeException($"{_assembly}: {_metadata.CustomAttributes.Count - _attributes} attributes stand at a place that is not read");
        }

        return _assembly;
    }

    private void ReadType(TypeModel type, TypeDefinition definition, Dictionary<TypeDefinitionHandle, TypeModel> types)
    {
        type.DeclaringType = definition.GetDeclaringType() is { IsNil: false } outer ? types[outer] : null;
        if (!definition.BaseType.IsNil)
        {
            type.BaseType = TypeOf(definition.BaseType);
            Mention(type.OwnMentions, type.BaseType, "base type");
        }

        foreach (var implementation in definition.GetInterfaceImplementations().Select(_metadata.GetInterfaceImplementation))
        {
            type.Interfaces.Add(TypeOf(implementation.Interface));
            Mention(type.OwnMentions, type.Interfaces[^1], "interface");
            ReadAttributes(implementation.GetCustomAttributes(), type.OwnMentions);
        }

        ReadTypeParameters(definition.GetGenericParameters(), type.OwnMentions);
        type.Attributes.AddRange(ReadAttributes(definition.GetCustomAttributes(), type.OwnMentions));
        foreach (var field in definition.GetFields().Select(_metadata.GetFieldDefinition))
        {
            At($"{type}.{_metadata.GetString(field.Name)}", () => ReadField(type, field));
        }

        var methods = new Dictionary<MethodDefinitionHandle, MethodModel>();
        foreach (var handle in definition.GetMethods())
        {
            var method = _metadata.GetMethodDefinition(handle);
            At($"{type}.{_metadata.GetString(method.Name)}", () => methods[handle] = ReadMethod(type, method));
        }

        foreach (var implementation in definition.GetMethodImplementations().Select(_metadata.GetMethodImplementation))
        {
            type.Explicit.Add(ReadExplicit(implementation, methods));
        }

        foreach (var property in definition.GetProperties().Select(_metadata.GetPropertyDefinition))
        {
            var accessors = property.GetAccessors();
            var any = _metadata.GetMethodDefinition(accessors.Getter.IsNil ? accessors.Setter : accessors.Getter);
            type.Properties.Add(new PropertyModel(_metadata.GetString(property.Name), property.DecodeSignature(this, null).ReturnType,
                any.Attributes.HasFlag(MethodAttributes.Static), !accessors.Setter.IsNil));
            ReadAttributes(property.GetCustomAttributes(), type.OwnMentions);
        }

        type.Events = definition.GetEvents().Count;
        foreach (var handler in definition.GetEvents().Select(_metadata.GetEventDefinition))
        {
            ReadAttributes(handler.GetCustomAttributes(), type.OwnMentions);
        }
    }

    private void ReadField(TypeModel type, FieldDefinition field)
    {
        var fieldType = field.DecodeSignature(this, null);
        var tools = field.GetCustomAttributes().Select(_metadata.GetCustomAttribute)
            .Where(a => AttributeType(a).FullName == "System.CodeDom.Compiler.GeneratedCodeAttribute").Select(FirstText).ToList();
        var constant = field.GetDefaultValue() is { IsNil: false } value ? _metadata.GetConstant(value) : (Constant?)null;
        type.Fields.Add(new FieldModel(_metadata.GetString(field.Name), fieldType, field.Attributes,
            constant is { } c ? _metadata.GetBlobReader(c.Value).ReadConstant(c.TypeCode) : null, ReadAttributes(field.GetCustomAttributes(), type.OwnMentions), tools));
        Mention(type.OwnMentions, fieldType, "field");
    }

    private MethodModel ReadMethod(TypeModel type, MethodDefinition definition)
    {
        var method = new MethodModel
        {
            Type = type, Name = _metadata.GetString(definition.Name), Flags = definition.Attributes, Signature = definition.DecodeSignature(this, null),
        };
        type.Methods.Add(method);
        foreach (var parameter in method.Signature.ParameterTypes)
        {
            Mention(method.Mentions, parameter, "parameter");
        }

        Mention(method.Mentions, method.Signature.ReturnType, "result");
        method.Attributes.AddRange(ReadAttributes(definition.GetCustomAttributes(), method.Mentions));
        foreach (var parameter in definition.GetParameters().Select(_metadata.GetParameter))
        {
            ReadAttributes(parameter.GetCustomAttributes(), method.Mentions);
        }

        ReadTypeParameters(definition.GetGenericParameters(), method.Mentions);
        if (definition.RelativeVirtualAddress != 0)
        {
            ReadBody(method, _image.GetMethodBody(definition.RelativeVirtualAddress));
        }

        return method;
    }

    private ExplicitImplementation ReadExplicit(MethodImplementation implementation, Dictionary<MethodDefinitionHandle, MethodModel> methods)
    {
        if (implementation.MethodBody.Kind != HandleKind.MethodDefinition)
        {
            throw new BadImageFormatException("the body of an explicit implementation stands in another type");
        }

        var body = methods[(MethodDefinitionHandle)implementation.MethodBody];
        if (implementation.MethodDeclaration.Kind == HandleKind.MemberReference)
        {
            var reference = _metadata.GetMemberReference((MemberReferenceHandle)implementation.MethodDeclaration);
            return new ExplicitImplementation(TypeOf(reference.Parent), _metadata.GetString(reference.Name),
                string.Join(",", reference.DecodeMethodSignature(this, null).ParameterTypes), body);
        }

        var declared = _metadata.GetMethodDefinition((MethodDefinitionHandle)implementation.MethodDeclaration);
        return new ExplicitImplementation(TypeUse.Definition(IdOf(declared.GetDeclaringType())), _metadata.GetString(declared.Name),
            string.Join(",", declared.DecodeSignature(this, null).ParameterTypes), body);
    }

    private void ReadTypeParameters(GenericParameterHandleCollection handles, List<Mention> mentions)
    {
        foreach (var parameter in handles.Select(_metadata.GetGenericParameter))
        {
            ReadAttributes(parameter.GetCustomAttributes(), mentions);
            foreach (var constraint in parameter.GetConstraints().Select(_metadata.GetGenericParameterConstraint))
            {
                Mention(mentions, TypeOf(constraint.Type), "constraint");
                ReadAttributes(constraint.GetCustomAttributes(), mentions);
            }
        }
    }

    // ---------- attributes ----------

    private List<string> ReadAttributes(CustomAttributeHandleCollection handles, List<Mention> mentions)
    {
        var names = new List<string>();
        foreach (var type in handles.Select(h => AttributeUse(_metadata.GetCustomAttribute(h))))
        {
            _attributes++;
            names.Add(type.Id.FullName);
            Mention(mentions, type, "attribute");
        }

        return names;
    }

    private void ReadGlobalAttributes(TypeDefinition global)
    {
        ReadAttributes(global.GetCustomAttributes(), _assembly.OwnMentions);
        foreach (var method in global.GetMethods().Select(_metadata.GetMethodDefinition))
        {
            ReadAttributes(method.GetCustomAttributes(), _assembly.OwnMentions);
        }

        foreach (var field in global.GetFields().Select(_metadata.GetFieldDefinition))
        {
            ReadAttributes(field.GetCustomAttributes(), _assembly.OwnMentions);
        }
    }

    /// <summary>The type of an attribute, with its type arguments if it is generic.</summary>
    private TypeUse AttributeUse(CustomAttribute attribute) => attribute.Constructor.Kind == HandleKind.MemberReference
        ? TypeOf(_metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent)
        : TypeOf(_metadata.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType());

    private TypeId AttributeType(CustomAttribute attribute) => AttributeUse(attribute).Id;

    private string FirstText(CustomAttribute attribute)
    {
        var value = _metadata.GetBlobReader(attribute.Value);
        value.ReadUInt16(); // the prolog
        return value.ReadSerializedString() ?? throw new BadImageFormatException("an attribute without its text");
    }

    // ---------- method bodies ----------

    private void ReadBody(MethodModel method, MethodBodyBlock body)
    {
        if (!body.LocalSignature.IsNil)
        {
            foreach (var local in _metadata.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(this, null))
            {
                Mention(method.Mentions, local, "local");
            }
        }

        foreach (var region in body.ExceptionRegions)
        {
            method.Regions.Add(new ProtectedRegion(region.Kind, region.TryOffset, region.TryOffset + region.TryLength,
                region.HandlerOffset, region.HandlerOffset + region.HandlerLength, region.FilterOffset));
            if (region.Kind == ExceptionRegionKind.Catch)
            {
                Mention(method.Mentions, TypeOf(region.CatchType), "catch", region.HandlerOffset);
            }
        }

        var il = body.GetILReader();
        while (il.RemainingBytes > 0)
        {
            method.Body.Add(ReadInstruction(method, ref il));
        }
    }

    private Instruction ReadInstruction(MethodModel method, ref BlobReader il)
    {
        var offset = il.Offset;
        short value = il.ReadByte();
        if (value == 0xFE)
        {
            value = unchecked((short)(0xFE00 | il.ReadByte()));
        }

        if (!OpCodesByValue.TryGetValue(value, out var code))
        {
            throw new BadImageFormatException($"unknown opcode {value:X} at {offset:X4}");
        }

        long number = 0;
        string? text = null;
        MemberUse? member = null;
        ImmutableArray<int> targets = [];
        switch (code.OperandType)
        {
            case OperandType.InlineNone:
                break;
            case OperandType.ShortInlineBrTarget:
                targets = [il.ReadSByte() + il.Offset];
                break;
            case OperandType.InlineBrTarget:
                targets = [il.ReadInt32() + il.Offset];
                break;
            case OperandType.InlineSwitch:
                var distances = new int[il.ReadInt32()];
                for (var i = 0; i < distances.Length; i++)
                {
                    distances[i] = il.ReadInt32();
                }

                var next = il.Offset;
                targets = [.. distances.Select(d => d + next)];
                break;
            case OperandType.ShortInlineI:
                number = il.ReadSByte();
                break;
            case OperandType.ShortInlineVar:
                number = il.ReadByte();
                break;
            case OperandType.InlineVar:
                number = il.ReadUInt16();
                break;
            case OperandType.InlineI:
                number = il.ReadInt32();
                break;
            case OperandType.InlineI8:
                number = il.ReadInt64();
                break;
            case OperandType.ShortInlineR:
                il.ReadSingle();
                break;
            case OperandType.InlineR:
                il.ReadDouble();
                break;
            case OperandType.InlineString:
                text = _metadata.GetUserString(MetadataTokens.UserStringHandle(il.ReadInt32() & 0xFFFFFF));
                break;
            case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig:
                member = ReadOperand(method.Mentions, Existing(il.ReadInt32()), code.Name!, offset);
                break;
            default:
                throw new BadImageFormatException($"unknown operand {code.OperandType} at {offset:X4}");
        }

        return new Instruction(offset, code, number, text, member, targets);
    }

    /// <summary>Records everything that the operand names. The types in the signature of a member that is named count as well (ADR-019 §2.3).</summary>
    private MemberUse? ReadOperand(List<Mention> mentions, EntityHandle handle, string code, int offset)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification:
                Mention(mentions, TypeOf(handle), code, offset);
                return null;
            case HandleKind.MethodDefinition:
                var method = _metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                return Method(TypeOf(method.GetDeclaringType()), method.Name, method.DecodeSignature(this, null));
            case HandleKind.FieldDefinition:
                var field = _metadata.GetFieldDefinition((FieldDefinitionHandle)handle);
                return Field(TypeOf(field.GetDeclaringType()), field.Name, field.DecodeSignature(this, null));
            case HandleKind.MemberReference:
                var reference = _metadata.GetMemberReference((MemberReferenceHandle)handle);
                return reference.GetKind() == MemberReferenceKind.Method
                    ? Method(TypeOf(reference.Parent), reference.Name, reference.DecodeMethodSignature(this, null))
                    : Field(TypeOf(reference.Parent), reference.Name, reference.DecodeFieldSignature(this, null));
            case HandleKind.MethodSpecification:
                var specification = _metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                var arguments = specification.DecodeSignature(this, null);
                foreach (var argument in arguments)
                {
                    Mention(mentions, argument, "generic method", offset);
                }

                var generic = ReadOperand(mentions, specification.Method, code, offset)!;
                return new MemberUse(generic.DeclaringType, generic.Name, generic.Signature, arguments);
            case HandleKind.StandaloneSignature:
                MentionSignature(_metadata.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(this, null), "call of a function pointer");
                return null;
            default:
                throw new BadImageFormatException($"unexpected operand {handle.Kind} at {offset:X4}");
        }

        void MentionSignature(MethodSignature<TypeUse> signature, string form)
        {
            foreach (var type in signature.ParameterTypes.Add(signature.ReturnType))
            {
                Mention(mentions, type, form, offset);
            }
        }

        MemberUse Method(TypeUse owner, StringHandle name, MethodSignature<TypeUse> signature)
        {
            Mention(mentions, owner, code, offset, _metadata.GetString(name));
            MentionSignature(signature, "signature of a member");
            return new MemberUse(owner, _metadata.GetString(name), signature, []);
        }

        MemberUse Field(TypeUse owner, StringHandle name, TypeUse type)
        {
            Mention(mentions, owner, code, offset, _metadata.GetString(name));
            Mention(mentions, type, "signature of a member", offset);
            return new MemberUse(owner, _metadata.GetString(name), null, []);
        }
    }

    private static void Mention(List<Mention> mentions, TypeUse type, string form, int offset = -1, string? member = null)
    {
        string? inside = null;
        foreach (var id in type.Definitions())
        {
            mentions.Add(inside is null
                ? new Mention(id, type.Core.Shape == TypeShape.FunctionPointer ? "function pointer" : form, type.NamesDefinition ? member : null, offset)
                : new Mention(id, inside, null, offset));
            inside ??= string.Intern($"{form}, inside a type"); // a handful of forms, named a hundred thousand times
        }
    }

    private EntityHandle Existing(int token)
    {
        var handle = MetadataTokens.EntityHandle(token);
        return !handle.IsNil && MetadataTokens.TryGetTableIndex(handle.Kind, out var table) && MetadataTokens.GetRowNumber(handle) <= _metadata.GetTableRowCount(table)
            ? handle
            : throw new BadImageFormatException($"token {token:X8} does not exist");
    }

    private void At(string place, Action read)
    {
        try
        {
            read();
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or InvalidCastException or InvalidOperationException)
        {
            throw new UnreadableCodeException($"{_assembly}: {place}: {ex.Message}", ex);
        }
    }

    // ---------- names ----------

    private static bool IsGlobal(TypeDefinitionHandle handle) => MetadataTokens.GetRowNumber(handle) == 1;

    /// <summary>A type is named in many places; its name is built once.</summary>
    private TypeUse TypeOf(EntityHandle handle) => _types.TryGetValue(handle, out var known) ? known : _types[handle] = handle.Kind switch
    {
        HandleKind.TypeDefinition => TypeUse.Definition(IdOf((TypeDefinitionHandle)handle)),
        HandleKind.TypeReference => TypeUse.Definition(IdOf((TypeReferenceHandle)handle)),
        HandleKind.TypeSpecification => _metadata.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null),
        _ => throw new BadImageFormatException($"unexpected type {handle.Kind}"),
    };

    private TypeId IdOf(TypeDefinitionHandle handle)
    {
        var definition = _metadata.GetTypeDefinition(handle);
        var name = _metadata.GetString(definition.Name);
        return new TypeId(_assembly.Name, !definition.GetDeclaringType().IsNil ? $"{IdOf(definition.GetDeclaringType()).FullName}+{name}" : Qualified(definition.Namespace, name));
    }

    private TypeId IdOf(TypeReferenceHandle handle)
    {
        var reference = _metadata.GetTypeReference(handle);
        var name = _metadata.GetString(reference.Name);
        switch (reference.ResolutionScope.Kind)
        {
            case HandleKind.TypeReference:
                var outer = IdOf((TypeReferenceHandle)reference.ResolutionScope);
                return new TypeId(outer.Assembly, $"{outer.FullName}+{name}");
            case HandleKind.AssemblyReference:
                var assembly = _metadata.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
                return new TypeId(_metadata.GetString(assembly.Name), Qualified(reference.Namespace, name));
            default:
                throw new BadImageFormatException($"{name} belongs to no assembly ({reference.ResolutionScope.Kind})");
        }
    }

    private string Qualified(StringHandle space, string name) => space.IsNil ? name : $"{_metadata.GetString(space)}.{name}";

    // ---------- types of assemblies that are not read, for TypeCatalog ----------

    /// <summary>Opens an assembly of a framework or package to look up single types.</summary>
    public static AssemblyReader Open(string path) => new(new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(path))));

    /// <summary>What a type is and what it directly derives from.</summary>
    public (TypeKind Kind, ImmutableArray<TypeId> Parents)? Find(string fullName)
    {
        _byName ??= _metadata.TypeDefinitions.Where(static h => !IsGlobal(h)).GroupBy(h => IdOf(h).FullName).ToDictionary(static g => g.Key, static g => g.First());
        if (!_byName.TryGetValue(fullName, out var handle))
        {
            return null;
        }

        var definition = _metadata.GetTypeDefinition(handle);
        var parents = definition.GetInterfaceImplementations().Select(i => TypeOf(_metadata.GetInterfaceImplementation(i).Interface).Id).ToList();
        var baseType = definition.BaseType.IsNil ? (TypeId?)null : TypeOf(definition.BaseType).Id;
        if (baseType is { } parent)
        {
            parents.Add(parent);
        }

        return (KindOf(fullName, definition.Attributes, baseType?.FullName), [.. parents]);
    }

    /// <summary>The assembly that a type was moved to.</summary>
    public string? MovedTo(string fullName)
    {
        _moved ??= _metadata.ExportedTypes.Select(_metadata.GetExportedType).Where(static e => e.Implementation.Kind == HandleKind.AssemblyReference).ToDictionary(
            e => Qualified(e.Namespace, _metadata.GetString(e.Name)),
            e => _metadata.GetString(_metadata.GetAssemblyReference((AssemblyReferenceHandle)e.Implementation).Name));
        return _moved.GetValueOrDefault(fullName.Split('+')[0]); // a nested type moves with the type around it
    }

    public static TypeKind KindOf(string fullName, TypeAttributes flags, string? baseType) => fullName switch
    {
        _ when flags.HasFlag(TypeAttributes.Interface) => TypeKind.Interface,
        "System.Object" => TypeKind.Object,
        "System.Delegate" or "System.MulticastDelegate" => TypeKind.Delegate,
        "System.ValueType" or "System.Enum" => TypeKind.Class,
        _ => baseType switch
        {
            "System.MulticastDelegate" => TypeKind.Delegate,
            "System.ValueType" => TypeKind.Struct,
            "System.Enum" => TypeKind.Enum,
            _ => TypeKind.Class,
        },
    };

    // ---------- signatures ----------

    public TypeUse GetSZArrayType(TypeUse elementType) => new(TypeShape.Array, TypeId.None, "", [elementType]);

    public TypeUse GetArrayType(TypeUse elementType, ArrayShape shape) => new(TypeShape.Array, TypeId.None, new string(',', shape.Rank), [elementType]);

    public TypeUse GetByReferenceType(TypeUse elementType) => new(TypeShape.Reference, TypeId.None, "", [elementType]);

    public TypeUse GetPointerType(TypeUse elementType) => new(TypeShape.Pointer, TypeId.None, "", [elementType]);

    public TypeUse GetPinnedType(TypeUse elementType) => new(TypeShape.Pinned, TypeId.None, "", [elementType]);

    public TypeUse GetFunctionPointerType(MethodSignature<TypeUse> signature) => new(TypeShape.FunctionPointer, TypeId.None, "", signature.ParameterTypes.Add(signature.ReturnType));

    public TypeUse GetGenericInstantiation(TypeUse genericType, ImmutableArray<TypeUse> typeArguments) => new(TypeShape.Constructed, genericType.Id, "", typeArguments);

    public TypeUse GetGenericTypeParameter(object? genericContext, int index) => new(TypeShape.Parameter, TypeId.None, $"!{index}", []);

    public TypeUse GetGenericMethodParameter(object? genericContext, int index) => new(TypeShape.Parameter, TypeId.None, $"!!{index}", []);

    public TypeUse GetModifiedType(TypeUse modifier, TypeUse unmodifiedType, bool isRequired) => new(TypeShape.Modified, TypeId.None, "", [unmodifiedType, modifier]);

    public TypeUse GetPrimitiveType(PrimitiveTypeCode typeCode) => new(TypeShape.Primitive, new TypeId("System.Runtime", $"System.{typeCode}"), "", []);

    public TypeUse GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => TypeOf(handle);

    public TypeUse GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => TypeOf(handle);

    public TypeUse GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
}
