using System.Runtime.CompilerServices;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M29: a port call outside a handler method, whoever calls it and when.

    namespace InAStaticHelper
    {
        internal static class Helper
        {
            public static Task GoAsync(IQuota quota, CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace InAnInstanceHelper
    {
        internal sealed class Helper(IQuota quota)
        {
            public async Task GoAsync(CancellationToken ct) => await quota.ReleaseAsync(1, ct);
        }
    }

    namespace InANestedType
    {
        internal sealed class Handler(IMembership membership) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);

            internal sealed class Helper(IQuota quota)
            {
                public Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
            }
        }
    }

    namespace InAnExtensionMethod
    {
        internal static class Helper
        {
            public static Task GoAsync(this IQuota quota, CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace InAPublicMethod
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);

            public Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace InAnAccessor
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public Task Released => quota.ReleaseAsync(1, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);
        }
    }

    namespace InAConstructor
    {
        internal sealed class Handler : ICommandHandler<Reserve, bool>
        {
            private readonly IMembership _membership;

            public Handler(IMembership membership, IQuota quota)
            {
                _membership = membership;
                _ = quota.ReleaseAsync(1, default);
            }

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await _membership.RecheckAsync(ct);
        }
    }

    namespace InAFieldInitializer
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private readonly Task _released = quota.ReleaseAsync(1, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await _released;
                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace InAStaticInitializer
    {
        internal sealed class Handler(IMembership membership) : ICommandHandler<Reserve, bool>
        {
            private static readonly IQuota? Shared = null;
            private static readonly Task? Released = Shared?.ReleaseAsync(1, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && Released is null;
        }
    }

    namespace InAnOperator
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private readonly IQuota _quota = quota;

            public static Task operator +(Handler handler, int quantity) => handler._quota.ReleaseAsync(quantity, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);
        }
    }

    namespace InAConversion
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private readonly IQuota _quota = quota;

            public static implicit operator Task(Handler handler) => handler._quota.ReleaseAsync(1, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);
        }
    }

    namespace InToString
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);

            public override string ToString() => quota.ReleaseAsync(1, default).Status.ToString();
        }
    }

    namespace InDispose
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, IDisposable
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);

            public void Dispose() => quota.ReleaseAsync(1, default);
        }
    }

    namespace BehindAGenericInterface
    {
        internal interface IStep<in T>
        {
            Task RunAsync(T value);
        }

        internal sealed class Step(IQuota quota) : IStep<int>
        {
            public Task RunAsync(int value) => quota.ReleaseAsync(value, default);
        }
    }

    namespace BehindAnExplicitImplementation
    {
        internal interface IStep
        {
            Task RunAsync();
        }

        internal sealed class Step(IQuota quota) : IStep
        {
            Task IStep.RunAsync() => quota.ReleaseAsync(1, default);
        }
    }

    namespace InADefaultMethod
    {
        internal interface IStep
        {
            IQuota Quota { get; }

            Task RunAsync() => Quota.ReleaseAsync(1, default);
        }
    }

    namespace BehindAStaticAbstractMember
    {
        internal interface IStep
        {
            static abstract Task RunAsync(IQuota quota);
        }

        internal sealed class Step : IStep
        {
            public static Task RunAsync(IQuota quota) => quota.ReleaseAsync(1, default);
        }
    }

    namespace BehindAFrameworkInterface
    {
        internal sealed class Order(IQuota quota) : IComparer<int>
        {
            public int Compare(int x, int y) => quota.ReleaseAsync(x, default).IsCompleted ? 1 : 0;
        }
    }

    namespace InABaseClass
    {
        internal abstract class Base(IQuota quota)
        {
            protected Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }

        internal sealed class Handler(IMembership membership, IQuota quota) : Base(quota), ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync(ct);
                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace InAFileLocalClass
    {
        file sealed class Helper(IQuota quota)
        {
            public Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }

        internal static class User
        {
            public static object Make(IQuota quota) => new Helper(quota);
        }
    }

    namespace InAModuleInitializer
    {
        internal static class Start
        {
            internal static IQuota? Quota;

            // It also puts a member into <Module>, which the reader has to see.
            [ModuleInitializer]
            internal static void Run() => Quota?.ReleaseAsync(1, default);
        }
    }

    namespace InAnEndpoint
    {
        internal static class Endpoints
        {
            public static void Map(List<Delegate> routes) => routes.Add(static (IQuota quota, CancellationToken ct) => quota.ReleaseAsync(1, ct));
        }
    }
}
