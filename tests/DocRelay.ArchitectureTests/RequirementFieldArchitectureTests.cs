using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DocRelay.Templates.Contracts.RequirementFields;
using DocRelay.Templates.Domain.RequirementFields;
using DocRelay.Templates.Infrastructure.RequirementFields;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.ArchitectureTests;

/// <summary>T01 enforcement rows (T01 evidence §12, §14): TM-38, TM-53, TM-55–TM-57, TM-61, TM-63, TM-66, TM-77, TM-78.</summary>
public sealed class RequirementFieldArchitectureTests
{
    private const BindingFlags Everything =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Assembly Contracts = typeof(IRequirementFieldCodec).Assembly;
    private static readonly Assembly Domain = typeof(RequirementFieldRules).Assembly;
    private static readonly Assembly Infrastructure = typeof(RequirementFieldCodec).Assembly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(static f => (OpCode)f.GetValue(null)!)
        .ToDictionary(static o => o.Value);

    [Fact] // TM-38
    public void Contracts_reference_nothing_and_domain_only_the_shared_kernel()
    {
        Assert.DoesNotContain(Contracts.GetReferencedAssemblies(), static a => a.Name!.StartsWith("DocRelay.", StringComparison.Ordinal));
        Assert.All(
            Domain.GetReferencedAssemblies().Where(static a => a.Name!.StartsWith("DocRelay.", StringComparison.Ordinal)),
            static a => Assert.Equal("DocRelay.SharedKernel", a.Name));
        Assert.DoesNotContain(Domain.GetReferencedAssemblies(), static a => a.Name!.StartsWith("FluentValidation", StringComparison.Ordinal));
    }

    [Fact] // TM-78
    public void Contracts_friend_assembly_is_exactly_templates_infrastructure() =>
        Assert.Equal(
            ["DocRelay.Templates.Infrastructure"],
            Contracts.GetCustomAttributes<InternalsVisibleToAttribute>().Select(static a => a.AssemblyName).Order(StringComparer.Ordinal));

    [Fact] // TM-55
    public void Exactly_one_production_implementation_of_the_port()
    {
        var implementations = IlCalls.DocRelayAssemblies().SelectMany(static a => a.GetTypes())
            .Where(static t => t is { IsClass: true, IsAbstract: false } && typeof(IRequirementFieldCodec).IsAssignableFrom(t))
            .Select(static t => $"{t.Assembly.GetName().Name}:{t.FullName}");
        Assert.Equal(["DocRelay.Templates.Infrastructure:DocRelay.Templates.Infrastructure.RequirementFields.RequirementFieldCodec"], implementations);
        Assert.True(typeof(RequirementFieldCodec).IsSealed);
    }

    [Fact] // TM-53 (production composition of the Templates module; host-level resolution is T01-T03's probe)
    public void The_codec_is_registered_once_as_a_singleton()
    {
        var services = new ServiceCollection();
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
        configuration["ConnectionStrings:DocRelayRuntime"] = "Host=unused;Database=unused;Username=unused";
        new DocRelay.Templates.Infrastructure.TemplatesModule().AddServices(services, configuration);
        var descriptor = Assert.Single(services, static d => d.ServiceType == typeof(IRequirementFieldCodec));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        Assert.Equal(typeof(RequirementFieldCodec), descriptor.ImplementationType);
    }

    [Fact] // TM-57, TM-61
    public void Contracts_types_hold_no_logic_and_outcomes_have_no_public_constructor()
    {
        var types = Contracts.GetTypes().Where(static t => t.Namespace == typeof(IRequirementFieldCodec).Namespace).ToList();
        Type[] outcomes =
        [
            typeof(ValidatedRequirementField), typeof(RequirementFieldListOutcome), typeof(StoredRequirementConfigOutcome),
            typeof(StoredRequirementFieldOutcome), typeof(StoredRequirementFieldListOutcome),
        ];
        Assert.All(outcomes, static t => Assert.Empty(t.GetConstructors(BindingFlags.Public | BindingFlags.Instance)));

        Type[] values = [typeof(RequirementField), typeof(RequirementFieldConfig), typeof(ChoiceOption)];
        foreach (var method in typeof(IRequirementFieldCodec).GetMethods())
        {
            Assert.DoesNotContain(method.GetParameters(), p => values.Any(v => v.IsAssignableFrom(p.ParameterType)));
        }

        var constantGetters = new List<string>();
        var generatedAccessors = 0;

        // No static members other than compiler-generated ones; methods only accessors, ToString/PrintMembers and
        // record plumbing. Callees of hand-written members are limited to BCL string building and the record's own members.
        foreach (var type in types)
        {
            Assert.DoesNotContain(type.GetFields(Everything), static f => f.IsStatic && !f.IsLiteral && !f.IsDefined(typeof(CompilerGeneratedAttribute)));
            foreach (var method in type.GetMethods(Everything).Where(static m => !m.IsSpecialName && !m.IsAbstract))
            {
                // Record plumbing (Equals, GetHashCode, <Clone>$, Deconstruct, PrintMembers, ToString) is compiler-generated;
                // the only hand-written members allowed are ToString and PrintMembers, and both may call only BCL string
                // building and the record's own members (T01 acceptance closeout, final review M-1).
                var generated = method.IsDefined(typeof(CompilerGeneratedAttribute));
                Assert.True(generated || method.Name is "ToString" or "PrintMembers", $"{type.Name}.{method.Name} is logic in Contracts");
                if (!generated)
                {
                    Assert.All(Operands(method).OfType<MethodBase>(), callee => Assert.True(
                        callee.DeclaringType!.Assembly.GetName().Name!.StartsWith("System.", StringComparison.Ordinal) || callee.DeclaringType.Assembly == typeof(object).Assembly || callee.DeclaringType.Assembly == Contracts,
                        $"{type.Name}.{method.Name} calls {callee.DeclaringType.FullName}.{callee.Name}"));
                }
            }

            // Property accessors and other special-name members (T01 acceptance closeout, TM-57): a compiler-generated one
            // must really be an auto-property accessor (or record plumbing), so a hand-applied [CompilerGenerated] cannot hide
            // logic; the only hand-written accessors allowed are the constant `Type` getters.
            foreach (var accessor in type.GetMethods(Everything).Where(static m => m.IsSpecialName && !m.IsAbstract))
            {
                if (accessor.IsDefined(typeof(CompilerGeneratedAttribute)))
                {
                    Assert.True(
                        IsAutoPropertyAccessor(accessor) || accessor.Name is "get_EqualityContract" or "op_Equality" or "op_Inequality",
                        $"{type.Name}.{accessor.Name} is marked compiler-generated but is not an auto-property accessor");
                    generatedAccessors++;
                    continue;
                }

                Assert.True(
                    accessor.Name == "get_Type" && IsConstantBody(accessor),
                    $"{type.Name}.{accessor.Name} is logic in Contracts (only auto-properties and constant Type getters are allowed)");
                constantGetters.Add($"{type.Name}.{accessor.Name}");
            }
        }

        // Non-vacuous: exactly the six configs' constant `Type` getters take the constant path, and accessors are inspected.
        Assert.Equal(6, constantGetters.Count);
        Assert.All(constantGetters, static g => Assert.EndsWith(".get_Type", g, StringComparison.Ordinal));
        Assert.True(generatedAccessors > 20, $"{generatedAccessors} compiler-generated accessors inspected");
    }

    /// <summary>
    /// True for the compiler's auto-property accessor shapes: <c>ldarg.0; ldfld &lt;Name&gt;k__BackingField; ret</c> for a
    /// getter and <c>ldarg.0; ldarg.1; stfld &lt;Name&gt;k__BackingField; ret</c> for a setter or init accessor, where the
    /// field is the property's own compiler-generated backing field.
    /// </summary>
    internal static bool IsAutoPropertyAccessor(MethodInfo accessor)
    {
        var il = accessor.GetMethodBody()?.GetILAsByteArray();
        var isGetter = accessor.Name.StartsWith("get_", StringComparison.Ordinal);
        var isSetter = accessor.Name.StartsWith("set_", StringComparison.Ordinal);
        int token;
        if (isGetter && il is [0x02, 0x7B, _, _, _, _, 0x2A])
        {
            token = BitConverter.ToInt32(il, 2);
        }
        else if (isSetter && il is [0x02, 0x03, 0x7D, _, _, _, _, 0x2A])
        {
            token = BitConverter.ToInt32(il, 3);
        }
        else
        {
            return false;
        }

        var field = accessor.Module.ResolveField(token, accessor.DeclaringType!.GetGenericArguments(), null);
        return field is not null && field.Name == $"<{accessor.Name[4..]}>k__BackingField" && field.DeclaringType == accessor.DeclaringType
            && field.IsDefined(typeof(CompilerGeneratedAttribute));
    }

    /// <summary>
    /// True when the IL only loads one constant and returns it (Release: <c>ldc; ret</c>; Debug adds
    /// <c>stloc.0; br.s; ldloc.0</c> and <c>nop</c>s). No call, field access or branch on data is possible in that shape.
    /// </summary>
    internal static bool IsConstantBody(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            return false;
        }

        var ops = new List<byte>();
        for (var i = 0; i < il.Length;)
        {
            var op = il[i++];
            switch (op)
            {
                case 0x00: // nop
                    continue;
                case >= 0x14 and <= 0x1E: // ldnull, ldc.i4.m1 … ldc.i4.8
                case 0x0A or 0x06 or 0x2A: // stloc.0, ldloc.0, ret
                    break;
                case 0x1F or 0x2B: // ldc.i4.s, br.s (1-byte operand)
                    i += 1;
                    break;
                case 0x20 or 0x22 or 0x72: // ldc.i4, ldc.r4, ldstr (4-byte operand)
                    i += 4;
                    break;
                case 0x21 or 0x23: // ldc.i8, ldc.r8 (8-byte operand)
                    i += 8;
                    break;
                default:
                    return false;
            }

            ops.Add(op);
        }

        static bool IsConstant(byte op) => op is (>= 0x14 and <= 0x1E) or 0x1F or 0x20 or 0x21 or 0x22 or 0x23 or 0x72;
        return (ops.Count == 2 && IsConstant(ops[0]) && ops[1] == 0x2A)
            || (ops.Count == 5 && IsConstant(ops[0]) && ops[1] == 0x0A && ops[2] == 0x2B && ops[3] == 0x06 && ops[4] == 0x2A);
    }

    [Fact] // TM-56 (strengthened: T01-T03 architect reviews MAJOR-5, M-1 and the Stage A confirmation m-1, m-2, m-3, Nit-1)
    public void Codec_and_helpers_are_stateless_and_call_no_io_clock_logger_or_pool()
    {
        var infraNs = typeof(RequirementFieldCodec).Namespace!;
        var domainNs = typeof(RequirementFieldRules).Namespace!;
        static bool In(Type t, string ns) => t.Namespace == ns || t.Namespace?.StartsWith(ns + ".", StringComparison.Ordinal) == true;

        // Roots: every type of the codec and Domain rules namespaces (and sub-namespaces), then the transitive closure of the
        // DocRelay types their code reaches (a helper moved to another namespace or assembly is scanned too). The Contracts
        // records are covered by TM-57/TM-61.
        var roots = Infrastructure.GetTypes().Where(t => In(t, infraNs)).Concat(Domain.GetTypes().Where(t => In(t, domainNs))).ToList();
        var scanned = new HashSet<Type>(roots);
        var queue = new Queue<Type>();
        foreach (var type in roots)
        {
            foreach (var method in type.GetMethods(Everything).Cast<MethodBase>().Concat(type.GetConstructors(Everything)))
            {
                foreach (var operand in Operands(method))
                {
                    var target = operand as Type ?? operand.DeclaringType;
                    while (target is { IsGenericType: true, IsGenericTypeDefinition: false })
                    {
                        target = target.GetGenericTypeDefinition();
                    }

                    if (target is not null && target.Assembly.GetName().Name!.StartsWith("DocRelay.", StringComparison.Ordinal)
                        && target.Assembly != Contracts && scanned.Add(target))
                    {
                        queue.Enqueue(target);
                    }
                }
            }
        }

        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            foreach (var method in type.GetMethods(Everything).Cast<MethodBase>().Concat(type.GetConstructors(Everything)))
            {
                foreach (var operand in Operands(method))
                {
                    var target = operand as Type ?? operand.DeclaringType;
                    while (target is { IsGenericType: true, IsGenericTypeDefinition: false })
                    {
                        target = target.GetGenericTypeDefinition();
                    }

                    if (target is not null && target.Assembly.GetName().Name!.StartsWith("DocRelay.", StringComparison.Ordinal)
                        && target.Assembly != Contracts && !target.IsGenericParameter && scanned.Add(target))
                    {
                        queue.Enqueue(target);
                    }
                }
            }
        }

        Assert.Contains(typeof(RequirementFieldCodec), scanned);
        Assert.NotNull(typeof(RequirementFieldCodec).GetConstructor(Type.EmptyTypes));
        // The codec is a DI singleton shared by every request and tenant: no instance state at all (primary-constructor captures
        // and auto-property backing fields count as fields).
        Assert.Empty(typeof(RequirementFieldCodec).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));

        // Only real compiler output is exempt: the attribute AND an unspeakable name (a hand-attributed user type is scanned).
        static bool CompilerOutput(Type t) => t.IsDefined(typeof(CompilerGeneratedAttribute)) && t.Name.StartsWith('<');
        // Lambda caches (<>c.<>9__N) are lazily initialized delegates of non-capturing lambdas, not state.
        static bool UserState(FieldInfo f) => f.IsStatic && !f.IsInitOnly && !f.IsLiteral && !CompilerOutput(f.DeclaringType!);

        // Deep immutability: an exact allow-list of immutable collection definitions with immutable element types (their
        // Builder types are nested and rejected), strings, primitives other than native-sized integers, enums and decimal.
        Type[] immutableDefinitions =
        [
            typeof(ImmutableArray<>), typeof(ImmutableList<>), typeof(ImmutableHashSet<>), typeof(ImmutableDictionary<,>),
            typeof(System.Collections.Frozen.FrozenSet<>), typeof(System.Collections.Frozen.FrozenDictionary<,>),
        ];
        bool Immutable(Type t) => t == typeof(string) || t.IsEnum || t == typeof(decimal) || (t.IsPrimitive && t != typeof(IntPtr) && t != typeof(UIntPtr))
            || (t.IsGenericType && !t.IsNested && immutableDefinitions.Contains(t.GetGenericTypeDefinition()) && t.GetGenericArguments().All(Immutable));

        // The existing constant name tables, pinned by name AND declared type.
        (string Name, Type Type)[] constantTables =
        [
            ("RequirementFieldCodec.FieldMembers", typeof(string[])), ("RequirementFieldV1Format.V1Types", typeof(string[])),
            ("RequirementFieldV1Format.V1Mime", typeof(string[])), ("RequirementFieldRules.AllowedMimeValues", typeof(IReadOnlyList<string>)),
        ];
        foreach (var type in scanned)
        {
            Assert.DoesNotContain(type.GetFields(Everything), UserState);
            if (CompilerOutput(type))
            {
                continue;
            }

            foreach (var field in type.GetFields(Everything).Where(static f => f.IsStatic && !f.IsLiteral))
            {
                Assert.False(field.IsDefined(typeof(ThreadStaticAttribute)), $"{type.Name}.{field.Name} is [ThreadStatic]");
                Assert.True(Immutable(field.FieldType) || constantTables.Contains(($"{type.Name}.{field.Name}", field.FieldType)),
                    $"{type.FullName}.{field.Name} is a static field of mutable type {field.FieldType}");
            }
        }

        string[] forbidden =
        [
            "Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO.File", "System.IO.Stream", "System.Buffers.ArrayPool", "System.Buffers.MemoryPool",
            "Microsoft.Extensions.Logging", "System.TimeProvider", "System.DateTime.get_Now", "System.DateTime.get_UtcNow", "System.DateTime.get_Today",
            "System.DateTimeOffset.get_", "System.Diagnostics.Stopwatch", "System.Random",
            // Single-threaded codec (TM-81 measures per thread), no I/O or PII sinks, no clock, no unsafe or unmanaged mutation.
            "System.Threading.", "System.Console", "System.Diagnostics.Debug", "System.Diagnostics.Trace", "System.Diagnostics.Activity",
            "System.Diagnostics.Tracing", "System.Environment", "System.Runtime.CompilerServices.Unsafe", "System.Runtime.InteropServices.Marshal",
            "System.Runtime.InteropServices.MemoryMarshal", "System.Runtime.InteropServices.NativeMemory",
            // Stage A reviews: no uninitialized memory (another request's freed data), no process-lifetime intern pool, no
            // escape hatch into the backing array of an immutable (possibly static) collection, no reflection (security m-2;
            // code review nit). CollectionsMarshal is allowed: the compiler emits SetCount/AsSpan for collection expressions,
            // and it reaches only List/Dictionary instances, which can never be static state here (mutable static types fail
            // above). ImmutableCollectionsMarshal.AsImmutableArray (compiler-emitted, wraps a fresh array) is allowed.
            "System.GC.AllocateUninitializedArray", "System.String.Intern", "System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray",
            "System.Reflection.", "System.Type.GetField", "System.Type.GetProperty", "System.Type.GetMethod", "System.Type.GetMember",
            "System.Type.GetConstructor", "System.Type.InvokeMember", "System.Activator",
        ];
        static bool SkipsLocalsInit(MemberInfo m) => m.IsDefined(typeof(SkipLocalsInitAttribute), inherit: false);
        foreach (var type in scanned)
        {
            Assert.False(type.Module.IsDefined(typeof(SkipLocalsInitAttribute)), $"{type.Module.Name} skips locals initialization");
            Assert.False(SkipsLocalsInit(type), $"{type.FullName} skips locals initialization");
        }

        foreach (var method in scanned.SelectMany(static t => t.GetMethods(Everything).Cast<MethodBase>().Concat(t.GetConstructors(Everything))))
        {
            Assert.False(SkipsLocalsInit(method), $"{method.DeclaringType!.Name}.{method.Name} skips locals initialization");
            foreach (var operand in Operands(method))
            {
                var name = operand is Type t ? t.FullName : $"{operand.DeclaringType?.FullName}.{operand.Name}";
                Assert.False(
                    name is not null && forbidden.Any(f => name.StartsWith(f, StringComparison.Ordinal)),
                    $"{method.DeclaringType!.Name}.{method.Name} uses {name}");
            }
        }
    }

    [Fact] // TM-63
    public void Only_the_codec_write_path_calls_the_rules()
    {
        var callers = IlCalls.DocRelayAssemblies()
            .Where(static a => a != Domain)
            .SelectMany(IlCalls.CallSites)
            .Where(static c => c.Callee.DeclaringType == typeof(RequirementFieldRules) || c.Callee.DeclaringType == typeof(NumberToken))
            .Select(static c => c.OwnerType.FullName!)
            .Distinct()
            .Order(StringComparer.Ordinal);
        Assert.Equal(["DocRelay.Templates.Infrastructure.RequirementFields.RequirementFieldCodec"], callers);
        Assert.Empty(IlCalls.Unresolved);
    }

    [Fact] // TM-77
    public void Frozen_readers_reference_nothing_in_templates_domain()
    {
        var reader = Infrastructure.GetType("DocRelay.Templates.Infrastructure.RequirementFields.RequirementFieldV1Format", throwOnError: true)!;
        var writer = Infrastructure.GetType("DocRelay.Templates.Infrastructure.RequirementFields.CanonicalJson", throwOnError: true)!;
        var scope = new[] { reader, writer }
            .SelectMany(static t => t.GetNestedTypes(Everything).Prepend(t))
            .SelectMany(static t => t.GetMethods(Everything).Cast<MethodBase>().Concat(t.GetConstructors(Everything)))
            .ToList();
        Assert.NotEmpty(scope);
        foreach (var method in scope)
        {
            foreach (var operand in Operands(method))
            {
                var assembly = operand is Type t ? t.Assembly : operand.DeclaringType?.Assembly;
                Assert.False(assembly == Domain, $"{method.DeclaringType!.Name}.{method.Name} references {operand} in Templates.Domain");
            }
        }
    }

    [Fact] // TM-66
    public void Type_enum_and_wire_values_are_a_bijection_with_the_contract()
    {
        string[] openApi = ["file", "short_text", "long_text", "number", "date", "single_choice"];
        var spec = File.ReadAllText(Path.Combine(ProjectGraph.FindRepositoryRoot(), "docs", "api", "openapi.yaml"));
        var lines = spec.Split('\n');
        var start = Array.IndexOf(lines, "    RequirementType:");
        var values = lines.Skip(start + 1).TakeWhile(static l => l.StartsWith("      ", StringComparison.Ordinal))
            .Where(static l => l.StartsWith("      - ", StringComparison.Ordinal)).Select(static l => l[8..].Trim());
        Assert.Equal(openApi, values);

        Assert.Equal(openApi.Length, Enum.GetValues<RequirementFieldType>().Length);
        var codec = new RequirementFieldCodec();
        foreach (var wire in openApi)
        {
            var config = wire switch
            {
                "file" => """{"schemaVersion":1,"maxFiles":1,"maxBytes":1,"allowedMime":["text/csv"]}""",
                "short_text" or "long_text" => """{"schemaVersion":1,"minLength":0,"maxLength":1}""",
                "number" => """{"schemaVersion":1,"scale":0}""",
                "date" => """{"schemaVersion":1}""",
                _ => """{"schemaVersion":1,"options":[{"value":"a","label":"A"}]}""",
            };
            var outcome = codec.ReadStoredConfig(wire, 1, config);
            Assert.Equal(StoredConfigFault.None, outcome.Fault);
        }
    }

    /// <summary>Every member and type operand of the method body: method, field and type tokens (not only calls).</summary>
    private static IEnumerable<MemberInfo> Operands(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        var typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var i = 0;
        while (i < il.Length)
        {
            OpCode op;
            if (il[i] == 0xFE)
            {
                op = OpCodesByValue[unchecked((short)(0xFE00 | il[i + 1]))];
                i += 2;
            }
            else
            {
                op = OpCodesByValue[il[i]];
                i += 1;
            }

            switch (op.OperandType)
            {
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                    var member = method.Module.ResolveMember(BitConverter.ToInt32(il, i), typeArgs, methodArgs);
                    if (member is not null)
                    {
                        yield return member;
                        if (member is MethodBase { DeclaringType: { } declaring })
                        {
                            yield return declaring;
                        }
                    }

                    i += 4;
                    break;
                case OperandType.InlineSwitch:
                    i += 4 + (4 * BitConverter.ToInt32(il, i));
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    i += 1;
                    break;
                case OperandType.InlineVar:
                    i += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    i += 8;
                    break;
                default:
                    i += 4;
                    break;
            }
        }
    }
}
