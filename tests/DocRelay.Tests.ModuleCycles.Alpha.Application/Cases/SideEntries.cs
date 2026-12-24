using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M30, second part: nobody enters code that reaches a port from the side, and nothing runs code that no instruction names.

    namespace CallsAQueryHandler
    {
        internal sealed class LookAgain(IQuota quota) : IQueryHandler<Look, bool>
        {
            public async Task<Result<bool>> HandleAsync(Look query, CancellationToken ct) => (await quota.ReserveAsync(0, ct)).Used > 0;
        }

        internal sealed class Handler(LookAgain look) : ICommandHandler<Reserve, bool>
        {
            public Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => look.HandleAsync(new Look(1), ct);
        }
    }

    namespace CallsAJob
    {
        internal sealed class Job(IQuota quota) : IDatabaseJobHandler
        {
            public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken ct) => (await quota.ReserveAsync(0, ct)).Used > 0;
        }

        internal sealed class Handler(Job job) : ICommandHandler<Reserve, bool>
        {
            public Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => job.ApplyAsync(null!, ct);
        }
    }

    namespace CallsAHandlerInterface
    {
        internal sealed class Handler(IQueryHandler<Look, bool> look) : ICommandHandler<Reserve, bool>
        {
            public Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => look.HandleAsync(new Look(1), ct);
        }
    }

    namespace NestedTypeUsesPrivateCode
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && await GoAsync(ct);

            private async Task<bool> GoAsync(CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;

            internal sealed class Side(Handler handler)
            {
                public Task<bool> RunAsync() => handler.GoAsync(default);
            }
        }
    }

    namespace NestedTypeIsMarkedGenerated
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && await GoAsync(ct);

            private async Task<bool> GoAsync(CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;

            [CompilerGenerated] // proves nothing: anybody can write it
            internal sealed class Side(Handler handler)
            {
                public Task<bool> RunAsync() => handler.GoAsync(default);
            }
        }
    }

    namespace UsesTheDispatcher
    {
        internal sealed class Handler(IDispatcher dispatcher) : ICommandHandler<Reserve, bool>
        {
            public Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => dispatcher.QueryAsync(new Look(1), ct);
        }
    }

    namespace InvokesAMethod
    {
        internal static class Helper
        {
            public static object? Run(MethodInfo method) => method.Invoke(null, null);
        }
    }

    namespace FindsAMemberByName
    {
        internal static class Helper
        {
            public static object? Run() => typeof(ReserveHandler).GetProperty("Quota");
        }
    }

    namespace ActivatesAType
    {
        internal static class Helper
        {
            public static object? Run(Type type) => Activator.CreateInstance(type);
        }
    }

    namespace UsesDynamic
    {
        internal static class Helper
        {
            public static object Run(dynamic target) => target.Go();
        }
    }

    namespace CompilesAnExpression
    {
        internal static class Helper
        {
            public static int Run(Expression<Func<int>> work) => work.Compile()();
        }
    }

    namespace BuildsAnExpressionByName
    {
        internal static class Helper
        {
            public static Expression Run(Expression target) => Expression.Call(target, "Go", null);
        }
    }

    namespace ReadsAPropertyByName { internal static class Helper { public static Expression Run(Expression target) => Expression.Property(target, "Quota"); } }

    namespace ReadsAFieldByName { internal static class Helper { public static Expression Run(Expression target) => Expression.Field(target, "Quota"); } }

    namespace ReadsAMemberByName { internal static class Helper { public static Expression Run(Expression target) => Expression.PropertyOrField(target, "Quota"); } }

    namespace CallsByNameOfVisualBasic
    {
        internal static class Helper
        {
            public static object? Run(object target) => Microsoft.VisualBasic.Interaction.CallByName(target, "Go", Microsoft.VisualBasic.CallType.Method);
        }
    }

    namespace CallsAFunctionPointer
    {
        internal static unsafe class Helper
        {
            public static void Run(delegate*<void> work) => work();
        }
    }

    namespace AccessesUnsafely
    {
        internal static class Helper
        {
            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GoAsync")]
            public static extern Task Run(ReserveHandler handler);
        }
    }

    namespace CastsUnsafely
    {
        internal static class Helper
        {
            public static IQuota Run(object target) => Unsafe.As<IQuota>(target);
        }
    }

    namespace InvokesADelegateLate
    {
        internal static class Helper
        {
            public static object? Run(Delegate work) => work.DynamicInvoke();
        }
    }

    namespace TakesTheMethodOfADelegate { internal static class Helper { public static MethodInfo Run(Delegate work) => work.Method; } }

    namespace MakesADelegateFromAPointer
    {
        internal static class Helper
        {
            public static Action Run(IntPtr work) => Marshal.GetDelegateForFunctionPointer<Action>(work);
        }
    }

    namespace ImplementsAnExecutor
    {
        internal sealed class Keeper : ITenantUnitOfWork
        {
            public Delegate? Work;

            public bool IsAvailable => true;

            public bool IsActive => true;

            public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken)
            {
                Work = work;
                return Task.FromResult(default(T)!);
            }
        }
    }

    namespace ImplementsTheRecheck
    {
        internal sealed class AlwaysAllowed : IMembership
        {
            public Task<bool> RecheckAsync(CancellationToken cancellationToken) => Task.FromResult(true);

            public ValueTask<bool> RecheckNowAsync(CancellationToken cancellationToken) => new(true);
        }
    }

    namespace ImplementsTheRecheckThroughABase
    {
        internal abstract class Base : IMembership
        {
            public Task<bool> RecheckAsync(CancellationToken cancellationToken) => Task.FromResult(true);

            public ValueTask<bool> RecheckNowAsync(CancellationToken cancellationToken) => new(true);
        }

        internal sealed class AlwaysAllowed : Base;
    }
}
