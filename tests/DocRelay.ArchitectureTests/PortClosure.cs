using System.Reflection;
using System.Runtime.CompilerServices;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.ArchitectureTests;

/// <summary>
/// The closure of a port implementation and what it may reference (ADR-019 §2.5.2, §2.5.3 with Amendment A1), for N01's INV-10. It is stricter than §2.5.4 asks outside a registered
/// component: the whole allow-list is applied, so the port keeps passing when a later story registers its module. ADR019-T01 replaces this with the complete extractor of ADR-019 §3.
/// </summary>
internal static class PortClosure
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>The BuildingBlocks and SharedKernel types of §2.5.3 (2) that a tenant-plane port needs, and Amendment A1's.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "Result`1", "Error", "FieldError", "ErrorCodes", "FieldErrorCodes", nameof(ITenantUnitOfWork), nameof(TransactionOutcome), "TransactionOutcome`1", nameof(TenantTransactionExtensions),
        nameof(IWorkspaceScope), "ICurrentActor", "ActorAudience", nameof(ModuleDbContext), nameof(ModuleDbContextOptions), nameof(TenantDbContext), nameof(ITenantRow), nameof(TenantSql), nameof(DatabaseRoles),
        nameof(IJobScheduler), nameof(ModuleJobType), nameof(JobLane), nameof(ExternalOutcomePolicy),
    };

    private static readonly Type[] ServiceLocation = [typeof(IServiceProvider), typeof(IServiceScopeFactory), typeof(IServiceScope), typeof(ActivatorUtilities), typeof(ServiceProviderServiceExtensions)];

    /// <summary>§2.5.3 (4), by declaring type and name.</summary>
    private static readonly HashSet<string> Invoking = new(StringComparer.Ordinal)
    {
        "System.Reflection.MethodBase.Invoke", "System.Reflection.ConstructorInfo.Invoke", "System.Type.InvokeMember", "System.Type.GetType", "System.Activator.CreateInstance",
        "System.Linq.Expressions.LambdaExpression.Compile", "System.Linq.Expressions.Expression`1.Compile", "System.Delegate.DynamicInvoke", "System.Delegate.CreateDelegate", "System.Reflection.MethodInfo.CreateDelegate",
        "System.Reflection.Assembly.GetType", "System.Reflection.Assembly.Load", "System.Reflection.Assembly.LoadFrom", "System.Reflection.Assembly.LoadFile", "System.AppContext.GetData",
        "System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer", "System.RuntimeMethodHandle.GetFunctionPointer", "System.Reflection.DispatchProxy.Create",
    };

    public static HashSet<Type> Of(Type root, Func<Type, bool> inModule)
    {
        var module = root.Assembly.GetTypes().Concat(IlCalls.DocRelayAssemblies().SelectMany(static a => a.GetTypes())).Where(inModule).Distinct().ToList();
        var closure = new HashSet<Type>();
        var pending = new Queue<Type>([root, .. module.Where(RunsAroundDataAccess)]);
        while (pending.TryDequeue(out var type))
        {
            if (!inModule(type) || !closure.Add(type))
            {
                continue;
            }

            foreach (var nested in type.GetNestedTypes(All).Where(static n => n.IsDefined(typeof(CompilerGeneratedAttribute))))
            {
                pending.Enqueue(nested);
            }

            foreach (var referenced in References(type).Select(static r => r.Type))
            {
                pending.Enqueue(referenced);
                if (IsDocRelay(referenced) && !referenced.IsSealed) // an interface, or a class whose members a subtype can override
                {
                    foreach (var implementation in module.Where(t => t != referenced && Implements(t, referenced)))
                    {
                        pending.Enqueue(implementation);
                    }
                }
            }
        }

        return closure;
    }

    public static List<string> Violations(Type root, Func<Type, bool> inModule)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in Of(root, inModule))
        {
            foreach (var (referenced, member) in References(type))
            {
                if (ServiceLocation.Contains(referenced))
                {
                    found.Add($"{type.Name} locates services ({referenced.Name})");
                }
                else if (IsDocRelay(referenced) && !inModule(referenced) && !Allowed.Contains(referenced.Name))
                {
                    found.Add($"{type.Name} references {referenced.FullName}");
                }

                if (referenced.Namespace is "System.Reflection.Emit" or "Microsoft.CSharp.RuntimeBinder" || referenced.FullName?.StartsWith("System.Runtime.CompilerServices.CallSite", StringComparison.Ordinal) == true)
                {
                    found.Add($"{type.Name} binds or builds code at run time ({referenced.Name})");
                }

                if (member?.DeclaringType is { } owner && Invoking.Contains($"{(owner.IsGenericType ? owner.GetGenericTypeDefinition() : owner).FullName}.{member.Name}"))
                {
                    found.Add($"{type.Name} invokes through {owner.Name}.{member.Name}");
                }
            }

            foreach (var field in type.GetFields(All).Where(static f => f.IsStatic && !f.IsLiteral && !IsCompilerCache(f)))
            {
                var holder = field.FieldType == typeof(object) || typeof(Delegate).IsAssignableFrom(field.FieldType) || field.FieldType.IsInterface;
                var generatedLog = field.IsInitOnly && typeof(Delegate).IsAssignableFrom(field.FieldType)
                    && field.GetCustomAttribute<System.CodeDom.Compiler.GeneratedCodeAttribute>()?.Tool == "Microsoft.Extensions.Logging.Generators";
                if (holder && !generatedLog)
                {
                    found.Add($"{type.Name}.{field.Name} is a static holder of {field.FieldType.Name}");
                }
            }
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    /// <summary>The compiler's caches of non-capturing lambdas and method groups (§2.5.3 (5)).</summary>
    private static bool IsCompilerCache(FieldInfo field) =>
        field.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute)) && field.DeclaringType!.Name is "<>c" or "<>O" && field.Name.StartsWith('<');

    /// <summary>What EF Core or the options system runs around a port's data access without being named by it (§2.5.2).</summary>
    private static bool RunsAroundDataAccess(Type type) =>
        type.IsClass && type.GetInterfaces().Any(static i => i.FullName == "Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor" || (i.IsGenericType && i.GetGenericTypeDefinition().FullName == "Microsoft.Extensions.Options.IValidateOptions`1"));

    private static bool IsDocRelay(Type type) => type.Assembly.GetName().Name!.StartsWith("DocRelay.", StringComparison.Ordinal);

    private static bool Implements(Type type, Type abstraction) =>
        abstraction.IsAssignableFrom(type) || type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == abstraction);

    /// <summary>Every type a type names: base types, interfaces, fields, signatures, locals, attributes and IL operands, with the signature types of each referenced member (§2.3).</summary>
    private static IEnumerable<(Type Type, MemberInfo? Member)> References(Type type)
    {
        var plain = new List<Type?> { type.BaseType, type.DeclaringType };
        plain.AddRange(type.GetInterfaces().Except(type.BaseType?.GetInterfaces() ?? [])); // its own: EF's DbContext, for example, exposes a provider that this type does not use
        plain.AddRange(type.GetFields(All).Select(static f => f.FieldType));
        plain.AddRange(type.GetCustomAttributesData().Select(static a => a.AttributeType));
        var members = new List<MemberInfo>();
        foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
        {
            plain.AddRange(Signature(method));
            plain.AddRange(method.GetMethodBody()?.LocalVariables.Select(static l => l.LocalType) ?? []);
            members.AddRange(IlCalls.Operands(method));
        }

        foreach (var member in members)
        {
            foreach (var named in Flatten(member switch
                     {
                         Type t => [t],
                         MethodBase m => [m.DeclaringType, .. Signature(m), .. m.IsGenericMethod ? m.GetGenericArguments() : []],
                         FieldInfo f => [f.DeclaringType, f.FieldType],
                         _ => [],
                     }))
            {
                yield return (named, member);
            }
        }

        foreach (var named in Flatten(plain))
        {
            yield return (named, null);
        }
    }

    private static IEnumerable<Type?> Signature(MethodBase method) =>
        method.GetParameters().Select(static p => p.ParameterType).Append((method as MethodInfo)?.ReturnType);

    private static IEnumerable<Type> Flatten(IEnumerable<Type?> types)
    {
        foreach (var type in types.OfType<Type>())
        {
            var core = type;
            while (core.HasElementType)
            {
                core = core.GetElementType()!;
            }

            if (core.IsGenericParameter)
            {
                continue;
            }

            yield return core.IsGenericType ? core.GetGenericTypeDefinition() : core;
            foreach (var argument in core.IsGenericType ? Flatten(core.GetGenericArguments()) : [])
            {
                yield return argument;
            }
        }
    }
}
