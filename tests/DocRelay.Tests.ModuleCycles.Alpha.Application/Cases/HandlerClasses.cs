namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M30, first part: a class that names a port is a sealed handler class and nothing else.

    namespace HandlerIsOpen
    {
        internal class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace HandlerIsGeneric
    {
        internal sealed class Handler<T>(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace HandlerHasABase
    {
        internal abstract class Base;

        internal sealed class Handler(IMembership membership, IQuota quota) : Base, ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace HandlerHasAnotherInterface
    {
        internal interface IMarker;

        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, IMarker
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace HandlerMethodIsInherited
    {
        internal abstract class Base(IQuota quota)
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;
        }

        internal sealed class Handler(IQuota quota) : Base(quota), ICommandHandler<Reserve, bool>;
    }

    namespace HandlerMethodIsExplicit
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            async Task<Result<bool>> ICommandHandler<Reserve, bool>.HandleAsync(Reserve command, CancellationToken ct)
            {
                await quota.ReserveAsync(1, ct);
                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace HandlerMethodIsExplicitAndCorrect
    {
        /// <summary>Correct.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            async Task<Result<bool>> ICommandHandler<Reserve, bool>.HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace QueryAndCommandInOneClass
    {
        internal sealed class Handler(IQuota quota) : IQueryHandler<Look, bool>, ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Look query, CancellationToken ct) => (await quota.ReserveAsync(0, ct)).Used > 0;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace JoinsTwoValues
    {
        /// <summary>Correct: for this <c>string.Join</c> the compiler writes helpers that use <c>Unsafe</c>.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await quota.ReleaseAsync(string.Join(",", ["a", command.ToString()]), ct);
                return true;
            }
        }
    }
}
