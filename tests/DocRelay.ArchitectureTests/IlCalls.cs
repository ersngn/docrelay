using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// Reads the compiled IL of DocRelay assemblies (System.Reflection only, no package) and resolves every call site to the
/// source member that owns it, including async state machines, lambdas and local functions. Used by guardrails that must
/// not depend on string matching over source text.
/// </summary>
internal static partial class IlCalls
{
    private const BindingFlags Everything =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(static f => (OpCode)f.GetValue(null)!)
        .ToDictionary(static o => o.Value);

    public sealed record CallSite(string Owner, MethodBase Callee, Type OwnerType);

    /// <summary>Method tokens that could not be resolved. The guardrails require none (fail closed, not silently skipped).</summary>
    public static System.Collections.Concurrent.ConcurrentBag<string> Unresolved { get; } = [];

    public static List<Assembly> DocRelayAssemblies() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "DocRelay.*.dll")
            .Where(static path => !Path.GetFileName(path).Contains("Tests", StringComparison.Ordinal))
            .Select(Assembly.LoadFrom)
            .ToList();

    /// <summary>Every call site in the assembly, attributed to <c>Namespace.Type.Member</c> of its source member.</summary>
    public static IEnumerable<CallSite> CallSites(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(Everything).Cast<MethodBase>().Concat(type.GetConstructors(Everything)))
            {
                var (ownerType, owner) = Owner(type, method);
                foreach (var callee in Callees(method))
                {
                    yield return new CallSite(owner, callee, ownerType);
                }
            }
        }
    }

    private static IEnumerable<MethodBase> Callees(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        var typeArgs = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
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
                case OperandType.InlineMethod:
                case OperandType.InlineTok: // ldtoken: methods referenced by LINQ expression trees
                    MemberInfo? member = null;
                    try
                    {
                        member = method.Module.ResolveMember(BitConverter.ToInt32(il, i), typeArgs, methodArgs);
                    }
                    catch (ArgumentException ex)
                    {
                        if (op.OperandType == OperandType.InlineMethod)
                        {
                            Unresolved.Add($"{method.DeclaringType?.FullName}.{method.Name}: {ex.GetType().Name}");
                        }
                    }

                    if (member is MethodBase callee)
                    {
                        yield return callee;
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

    /// <summary>
    /// Every string literal the assembly's code loads (constants are inlined where they are used), attributed like a
    /// call site.
    /// </summary>
    public static IEnumerable<(string Owner, Type OwnerType, string Text)> StringLiterals(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(Everything).Cast<MethodBase>().Concat(type.GetConstructors(Everything)))
            {
                var (ownerType, owner) = Owner(type, method);
                foreach (var text in LoadedStrings(method))
                {
                    yield return (owner, ownerType, text);
                }
            }
        }
    }

    private static IEnumerable<string> LoadedStrings(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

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

            if (op.OperandType == OperandType.InlineString)
            {
                yield return method.Module.ResolveString(BitConverter.ToInt32(il, i));
            }

            i += op.OperandType switch
            {
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, i)),
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                _ => 4,
            };
        }
    }

    /// <summary>Every member and type operand of the method body: method, field and type tokens (not only calls).</summary>
    public static IEnumerable<MemberInfo> Operands(MethodBase method)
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

    /// <summary>Maps compiler-generated state machines, closures and local functions back to their source member.</summary>
    private static (Type Type, string Owner) Owner(Type type, MethodBase method)
    {
        var member = method.Name;
        if (Generated().Match(method.Name) is { Success: true } local)
        {
            member = local.Groups[1].Value;
        }

        var current = type;
        while (current.DeclaringType is { } outer && (current.Name.StartsWith('<') || current.Name.Contains("DisplayClass", StringComparison.Ordinal)))
        {
            if (Generated().Match(current.Name) is { Success: true } machine)
            {
                member = machine.Groups[1].Value;
            }

            current = outer;
        }

        return (current, $"{current.FullName}.{member}");
    }

    [GeneratedRegex(@"^<+(\w+)>[a-z]__", RegexOptions.CultureInvariant)]
    private static partial Regex Generated();
}
