using System.Runtime.CompilerServices;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M31: private code that the handler method uses, before the re-check, after it, or never; and code that runs later.

    namespace PrivateMethodBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync(ct);
                return await membership.RecheckAsync(ct);
            }

            private Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace PrivateChainBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await FirstAsync(ct);
                return await membership.RecheckAsync(ct);
            }

            private async Task FirstAsync(CancellationToken ct) => await SecondAsync(ct);

            private async Task SecondAsync(CancellationToken ct) => await quota.ReleaseAsync(1, ct);
        }
    }

    namespace OverloadOfTheHandlerMethodBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await HandleAsync(command.Quantity, ct);
                return await membership.RecheckAsync(ct);
            }

            private Task HandleAsync(int quantity, CancellationToken ct) => quota.ReleaseAsync(quantity, ct);
        }
    }

    namespace GenericOverloadBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync<int>(ct);
                return await membership.RecheckAsync(ct);
            }

            private Task GoAsync(CancellationToken ct) => Task.CompletedTask;

            private Task GoAsync<T>(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace OverloadByReferenceBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var quantity = command.Quantity;
                Go(ref quantity);
                return FinishAsync(ct);
            }

            private async Task<Result<bool>> FinishAsync(CancellationToken ct) => await membership.RecheckAsync(ct);

            private Task Go(int quantity) => Task.CompletedTask;

            private Task Go(ref int quantity) => quota.ReleaseAsync(quantity, default);
        }
    }

    namespace OverloadByArrayRankBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync(new int[1, 1]);
                return await membership.RecheckAsync(ct);
            }

            private Task GoAsync(int[] quantities) => Task.CompletedTask;

            private Task GoAsync(int[,] quantities) => quota.ReleaseAsync(quantities[0, 0], default);
        }
    }

    namespace ConversionByResultBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private readonly IQuota _quota = quota;

            // Two conversions with the same name and parameter: only the result tells them apart.
            public static explicit operator int(Handler handler) => 1;

            public static explicit operator Task(Handler handler) => handler._quota.ReleaseAsync(1, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await (Task)this;
                return await membership.RecheckAsync(ct) && (int)this > 0;
            }
        }
    }

    namespace PrivateAccessorBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private Task Released => quota.ReleaseAsync(1, default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await Released;
                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace LocalFunctionBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync();
                return await membership.RecheckAsync(ct);

                Task GoAsync() => quota.ReleaseAsync(command.Quantity, ct);
            }
        }
    }

    namespace StaticLocalFunctionBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync(quota, ct);
                return await membership.RecheckAsync(ct);

                static async Task GoAsync(IQuota quota, CancellationToken ct) => await quota.ReleaseAsync(1, ct);
            }
        }
    }

    namespace PrivateCodeNobodyUses
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);

            private Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace PrivateCodeAfter
    {
        /// <summary>Correct: every kind of private code after the re-check, and harmless overloads before it.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private Task Released => quota.ReleaseAsync("accessor", default);

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await GoAsync(1);
                await GoAsync([1]);
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await GoAsync("one");
                await GoAsync(new int[1, 1]);
                await GoAsync<int>("generic");
                await Released;
                await LocalAsync();
                await StaticAsync(quota, ct);
                return await HandleAsync(command.Quantity, ct);

                Task LocalAsync() => quota.ReleaseAsync(command.Quantity, ct);

                static async Task StaticAsync(IQuota quota, CancellationToken ct) => await quota.ReleaseAsync(1, ct);
            }

            private async Task<Result<bool>> HandleAsync(int quantity, CancellationToken ct) => (await quota.ReserveAsync(quantity, ct)).Used > 0;

            private Task GoAsync(int quantity) => Task.CompletedTask;

            private Task GoAsync(int[] quantities) => Task.CompletedTask;

            private Task GoAsync(int[,] quantities) => quota.ReleaseAsync(quantities[0, 0], default);

            private Task GoAsync(string key) => quota.ReleaseAsync(key, default);

            private Task GoAsync<T>(string key) => quota.ReleaseAsync(key + typeof(T), default);
        }
    }

    namespace IteratorRunsLater
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                foreach (var step in Steps(ct))
                {
                    await step;
                }

                return true;
            }

            private IEnumerable<Task> Steps(CancellationToken ct)
            {
                yield return quota.ReleaseAsync(1, ct);
                yield return quota.ReleaseAsync(2, ct);
            }
        }
    }

    namespace AsyncIteratorRunsLater
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await foreach (var used in StepsAsync())
                {
                    if (used > 1)
                    {
                        return false;
                    }
                }

                return true;
            }

            private async IAsyncEnumerable<int> StepsAsync([EnumeratorCancellation] CancellationToken ct = default)
            {
                yield return (await quota.ReserveAsync(1, ct)).Used;
            }
        }
    }

    namespace OwnBuilderRunsLater
    {
        [AsyncMethodBuilder(typeof(LaterBuilder))]
        internal sealed class Later
        {
            public Action? Start;
        }

        internal sealed class LaterBuilder
        {
            public Later Task { get; } = new();

            public static LaterBuilder Create() => new();

            public void Start<TStateMachine>(ref TStateMachine stateMachine)
                where TStateMachine : IAsyncStateMachine
            {
                IAsyncStateMachine kept = stateMachine;
                Task.Start = kept.MoveNext;
            }

            public void SetStateMachine(IAsyncStateMachine stateMachine)
            {
            }

            public void SetResult()
            {
            }

            public void SetException(Exception exception)
            {
            }

            public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
                where TAwaiter : INotifyCompletion
                where TStateMachine : IAsyncStateMachine
            {
            }

            public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
                where TAwaiter : ICriticalNotifyCompletion
                where TStateMachine : IAsyncStateMachine
            {
            }
        }

        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                GoAsync(ct);
                return true;
            }

            private async Later GoAsync(CancellationToken ct) => await quota.ReleaseAsync(1, ct);
        }
    }

    namespace AsyncVoidRunsLater
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                Go(ct); // nobody can wait for it, so its port call may run after the transaction
                return true;
            }

            private async void Go(CancellationToken ct) => await quota.ReleaseAsync(1, ct);
        }
    }
}
