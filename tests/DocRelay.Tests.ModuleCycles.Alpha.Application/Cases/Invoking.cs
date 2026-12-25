using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M16: every way to locate a service (rule (3)).

    namespace LocatesInAProvider { internal sealed class Access(IServiceProvider services) : AccessBase { public object? Go() => services.GetService(typeof(string)); } }

    namespace LocatesInAScopeFactory { internal sealed class Access(IServiceScopeFactory scopes) : AccessBase { public void Go() => scopes.CreateScope(); } }

    namespace LocatesInAScope { internal sealed class Access(IServiceScope scope) : AccessBase { public void Go() => scope.Dispose(); } }

    namespace LocatesWithActivatorUtilities { internal sealed class Access : AccessBase { public object Go() => ActivatorUtilities.CreateInstance<string>(null!); } }

    namespace LocatesWithAnExtension { internal sealed class Access : AccessBase { public object Go() => ServiceProviderServiceExtensions.GetRequiredService<string>(null!); } }

    namespace LocatesInAKeyedProvider { internal sealed class Access(IKeyedServiceProvider services) : AccessBase { public object? Go() => services.GetKeyedService(typeof(string), "key"); } }

    namespace LocatesInTheRequest { internal sealed class Access(HttpContext context) : AccessBase { public object? Go() => context.RequestServices.GetService(typeof(string)); } }

    namespace TakesTheProviderOfTheRequest { internal sealed class Access(HttpContext context) : AccessBase { public object Go() => context.RequestServices; } }

    /// <summary>Correct: the same class without that call.</summary>
    namespace HoldsTheRequest { internal sealed class Access(HttpContext context) : AccessBase { public string Go() => context.TraceIdentifier; } }

    // Matrix row M17: every member that runs code which nothing names (rule (4)).

    namespace RunsMethodBase { internal sealed class Access : AccessBase { public object? Go(MethodBase method) => method.Invoke(null, null); } }

    namespace RunsAConstructor { internal sealed class Access : AccessBase { public object Go(ConstructorInfo constructor) => constructor.Invoke(null); } }

    namespace RunsAMemberByName { internal sealed class Access : AccessBase { public object? Go(Type type) => type.InvokeMember("Go", BindingFlags.InvokeMethod, null, null, null); } }

    namespace FindsATypeByName { internal sealed class Access : AccessBase { public Type? Go() => Type.GetType("Name"); } }

    namespace ActivatesByName { internal sealed class Access : AccessBase { public object? Go(Type type) => Activator.CreateInstance(type); } }

    namespace CompilesALambda { internal sealed class Access : AccessBase { public Delegate Go(LambdaExpression lambda) => lambda.Compile(); } }

    namespace CompilesATypedLambda { internal sealed class Access : AccessBase { public int Go(Expression<Func<int>> lambda) => lambda.Compile()(); } }

    namespace InvokesDynamically { internal sealed class Access : AccessBase { public object? Go(Delegate work) => work.DynamicInvoke(); } }

    namespace CreatesADelegate { internal sealed class Access : AccessBase { public Delegate Go(MethodInfo method) => Delegate.CreateDelegate(typeof(Action), method); } }

    namespace CreatesADelegateFromAMethod { internal sealed class Access : AccessBase { public Action Go(MethodInfo method) => method.CreateDelegate<Action>(); } }

    namespace FindsATypeInAnAssembly { internal sealed class Access : AccessBase { public Type? Go(Assembly assembly) => assembly.GetType("Name"); } }

    namespace LoadsAnAssembly { internal sealed class Access : AccessBase { public Assembly Go() => Assembly.Load("Name"); } }

    namespace WrapsAFunctionPointer { internal sealed class Access : AccessBase { public Action Go(IntPtr pointer) => Marshal.GetDelegateForFunctionPointer<Action>(pointer); } }

    namespace TakesAFunctionPointer { internal sealed class Access : AccessBase { public IntPtr Go(RuntimeMethodHandle handle) => handle.GetFunctionPointer(); } }

    namespace MakesAProxy { internal sealed class Access : AccessBase { public object Go() => DispatchProxy.Create<IDisposable, DispatchProxy>(); } }

    namespace EmitsCode { internal sealed class Access : AccessBase { public object Go() => new DynamicMethod("go", typeof(void), null); } }

    namespace BindsAtRunTime { internal sealed class Access : AccessBase { public object Go(dynamic target) => target.Go(); } }

    namespace ReadsAppContextData { internal sealed class Access : AccessBase { public object? Go() => AppContext.GetData("name"); } }

    namespace RunsAMethodInvoker { internal sealed class Access : AccessBase { public object? Go(MethodInfo method) => MethodInvoker.Create(method).Invoke(null); } }

    namespace RunsAConstructorInvoker { internal sealed class Access : AccessBase { public object Go(ConstructorInfo constructor) => ConstructorInvoker.Create(constructor).Invoke(); } }

    namespace ReadsAPropertyByReflection { internal sealed class Access : AccessBase { public object? Go(PropertyInfo property) => property.GetValue(null); } }

    namespace WritesAPropertyByReflection { internal sealed class Access : AccessBase { public void Go(PropertyInfo property) => property.SetValue(null, null); } }

    namespace AccessesPrivateCode { internal sealed class Access : AccessBase { [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GoAsync")] public static extern Task Go(AlphaStore store); } }
}
