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

        // No static members other than compiler-generated ones; methods only accessors, ToString/PrintMembers and
        // record plumbing. Callees of hand-written members are limited to BCL string building and the record's own members.
        foreach (var type in types)
        {
            Assert.DoesNotContain(type.GetFields(Everything), static f => f.IsStatic && !f.IsLiteral && !f.IsDefined(typeof(CompilerGeneratedAttribute)));
            foreach (var method in type.GetMethods(Everything).Where(static m => !m.IsSpecialName && !m.IsAbstract))
            {
                Assert.True(
                    method.Name is "ToString" or "PrintMembers" or "Equals" or "GetHashCode" or "<Clone>$" or "Deconstruct" or "get_EqualityContract"
                    || method.IsDefined(typeof(CompilerGeneratedAttribute)),
                    $"{type.Name}.{method.Name} is logic in Contracts");
                if (method.Name is "ToString" && !method.IsDefined(typeof(CompilerGeneratedAttribute)))
                {
                    Assert.All(Operands(method).OfType<MethodBase>(), callee => Assert.True(
                        callee.DeclaringType!.Assembly.GetName().Name!.StartsWith("System.", StringComparison.Ordinal) || callee.DeclaringType.Assembly == typeof(object).Assembly || callee.DeclaringType.Assembly == Contracts,
                        $"{type.Name}.ToString calls {callee.DeclaringType.FullName}.{callee.Name}"));
                }
            }
        }
    }

    [Fact] // TM-56
    public void Codec_and_helpers_are_stateless_and_call_no_io_clock_logger_or_pool()
    {
        // Every type of the codec and of the Domain rules namespace (a new helper type is scanned automatically; confirmation review M-1).
        var codecTypes = Infrastructure.GetTypes().Where(static t => t.Namespace == typeof(RequirementFieldCodec).Namespace)
            .Concat(Domain.GetTypes().Where(static t => t.Namespace == typeof(RequirementFieldRules).Namespace && t != typeof(RequirementFieldRules)))
            .ToList();
        // Compiler-generated lambda caches (<>c.<>9__N) are lazily initialized delegates, not state.
        static bool UserState(FieldInfo f) => f.IsStatic && !f.IsInitOnly && !f.IsLiteral && !f.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute));
        Assert.NotNull(typeof(RequirementFieldCodec).GetConstructor(Type.EmptyTypes));
        // The codec is a DI singleton shared by every request and tenant: it holds no instance state at all (primary-constructor
        // captures and auto-property backing fields count as fields).
        Assert.Empty(typeof(RequirementFieldCodec).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        foreach (var type in codecTypes.Append(typeof(RequirementFieldRules)))
        {
            Assert.DoesNotContain(type.GetFields(Everything), UserState);
        }

        // T01-T03 (architect review MAJOR-5): no shared mutable buffer may hide behind a readonly static (a scratch
        // StringBuilder or char[] would mix one request's text into another's canonical payload). Allowed: strings,
        // primitives, enums, immutable and frozen collections. The existing constant name tables are listed explicitly.
        string[] constantTables = ["RequirementFieldCodec.FieldMembers", "RequirementFieldV1Format.V1Types", "RequirementFieldV1Format.V1Mime", "RequirementFieldRules.AllowedMimeValues"];
        static bool Immutable(Type t) => t == typeof(string) || t.IsPrimitive || t.IsEnum || t == typeof(decimal)
            || (t.IsGenericType && t.GetGenericTypeDefinition().Namespace is "System.Collections.Immutable" or "System.Collections.Frozen");
        foreach (var type in codecTypes.Append(typeof(RequirementFieldRules)).Where(static t => !t.IsDefined(typeof(CompilerGeneratedAttribute))))
        {
            foreach (var field in type.GetFields(Everything).Where(static f => f.IsStatic && !f.IsLiteral))
            {
                Assert.False(field.IsDefined(typeof(ThreadStaticAttribute)), $"{type.Name}.{field.Name} is [ThreadStatic]");
                Assert.True(Immutable(field.FieldType) || constantTables.Contains($"{type.Name}.{field.Name}"),
                    $"{type.Name}.{field.Name} is a static field of mutable type {field.FieldType.Name}");
            }
        }

        string[] forbidden =
        [
            "Microsoft.EntityFrameworkCore", "Npgsql", "System.Net", "System.IO.File", "System.IO.Stream", "System.Buffers.ArrayPool", "System.Buffers.MemoryPool",
            "Microsoft.Extensions.Logging", "System.TimeProvider", "System.DateTime.get_Now", "System.DateTime.get_UtcNow", "System.DateTime.get_Today",
            "System.DateTimeOffset.get_", "System.Diagnostics.Stopwatch", "System.Random",
        ];
        foreach (var method in codecTypes.Append(typeof(RequirementFieldRules)).SelectMany(static t => t.GetMethods(Everything).Cast<MethodBase>().Concat(t.GetConstructors(Everything))))
        {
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
