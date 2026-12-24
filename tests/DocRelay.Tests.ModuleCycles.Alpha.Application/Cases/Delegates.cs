using System.Linq.Expressions;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M32: a delegate that reaches a port goes directly to a listed executor, or it does not exist.

    namespace KeptInALocal
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                Func<Task> work = () => quota.ReleaseAsync(1, ct);
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await work();
                return true;
            }
        }
    }

    namespace KeptInAField
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private Func<Task>? _work;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                _work = () => quota.ReleaseAsync(1, default);
                return true;
            }
        }
    }

    namespace KeptInAProperty
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private Func<CancellationToken, Task>? Work { get; set; }

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                Work = GoAsync;
                return true;
            }

            private Task GoAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace AddedToAnEvent
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private event Action? Finished;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                Finished += () => quota.ReleaseAsync(1, default);
                return true;
            }
        }
    }

    namespace KeptInAnArray
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                Func<Task>[] work = [() => quota.ReleaseAsync(1, ct), () => Task.CompletedTask];
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await work[0]();
                return true;
            }
        }
    }

    namespace KeptInAClosure
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                Func<Task> inner = () => quota.ReleaseAsync(1, ct);
                Func<Task> outer = async () => await inner();
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await outer();
                return true;
            }
        }
    }

    namespace WrappedInAnotherDelegate
    {
        internal delegate Task Step();

        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                var step = new Step(new Func<Task>(() => quota.ReleaseAsync(1, ct)));
                await step();
                return true;
            }
        }
    }

    namespace MethodGroupOfThePort
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                Func<int, CancellationToken, Task> release = quota.ReleaseAsync;
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await release(1, ct);
                return true;
            }
        }
    }

    namespace InAnExpressionTree
    {
        internal sealed class Handler(IMembership membership) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                Expression<Func<IQuota, Task>> release = q => q.ReleaseAsync(1, default);
                return release.Body.Type == typeof(Task);
            }
        }
    }

    namespace GivenToAHelper
    {
        internal static class Helper
        {
            public static Task RunAsync(Func<Task> work) => work();
        }

        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await Helper.RunAsync(() => quota.ReleaseAsync(1, ct));
                return true;
            }
        }
    }

    namespace GivenToTheThreadPool
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                ThreadPool.QueueUserWorkItem(_ => quota.ReleaseAsync(1, default));
                return true;
            }
        }
    }

    namespace GivenToAnExecutorAndKept
    {
        internal sealed class Handler(IMembership membership, IQuota quota, ITenantUnitOfWork unitOfWork) : ICommandHandler<Reserve, bool>
        {
            private Func<CancellationToken, Task<TransactionOutcome<bool>>>? _work;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                Func<CancellationToken, Task<TransactionOutcome<bool>>> work = async token =>
                {
                    await quota.ReleaseAsync(1, token);
                    return TransactionOutcome.Commit(true);
                };
                _work = work;
                return await unitOfWork.ExecuteAsync(work, ct);
            }
        }
    }

    namespace BesideAnotherExecutorCall
    {
        internal sealed class Handler(IMembership membership, IQuota quota, ITenantUnitOfWork unitOfWork) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                Func<Task> kept = () => quota.ReleaseAsync(1, ct);
                var result = await unitOfWork.ExecuteAsync(static _ => Task.FromResult(TransactionOutcome.Commit(true)), ct);
                await kept();
                return result;
            }
        }
    }

    namespace GivenToAnExecutorBeforeTheRecheck
    {
        internal sealed class Handler(IMembership membership, IQuota quota, ITenantUnitOfWork unitOfWork) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await unitOfWork.ExecuteAsync(
                    async token =>
                    {
                        await quota.ReleaseAsync(1, token);
                        return TransactionOutcome.Commit(true);
                    },
                    ct);
                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace GivenToAnExecutor
    {
        /// <summary>Correct: the re-check before the executor or inside its work, a private method as the work, in a loop and nested.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota, ITenantUnitOfWork unitOfWork, IControlPlaneTransaction controlPlane, AlphaTenantContext tenant)
            : ICommandHandler<Reserve, bool>, ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct).ConfigureAwait(false))
                {
                    return Error.Forbidden;
                }

                for (var i = 0; i < command.Quantity; i++)
                {
                    await unitOfWork.ExecuteAsync(
                        async token =>
                        {
                            await quota.ReleaseAsync(i, token);
                            return await controlPlane.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, WorkAsync, token);
                        },
                        ct).ConfigureAwait(false);
                }

                await tenant.ExecuteInTenantTransactionAsync(token => quota.ReleaseAsync("tenant", token), ct);
                return true;
            }

            public Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => unitOfWork.ExecuteAsync<Result<bool>>(
                async token =>
                {
                    if (!await membership.RecheckAsync(token))
                    {
                        return TransactionOutcome.Rollback<Result<bool>>(Error.Forbidden);
                    }

                    await quota.ReleaseAsync(command.Key, token);
                    return TransactionOutcome.Commit<Result<bool>>(true);
                },
                ct);

            private async Task<TransactionOutcome<TransactionOutcome<bool>>> WorkAsync(CancellationToken ct)
            {
                await quota.ReleaseAsync(1, ct);
                return TransactionOutcome.Commit(TransactionOutcome.Commit(true));
            }
        }

        internal sealed class AlphaTenantContext(DbContextOptions options, DocRelay.BuildingBlocks.Application.Tenancy.IWorkspaceScope scope) : TenantDbContext(options, scope)
        {
            public override string Schema => "alpha";
        }
    }
}
