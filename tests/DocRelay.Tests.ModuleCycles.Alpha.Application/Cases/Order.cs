namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M28: where the port call stands in a command handler method.

    namespace BeforeTheRecheck
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await quota.ReserveAsync(command.Quantity, ct);
                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace OnOneBranchBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (command.Quantity > 1)
                {
                    await quota.ReserveAsync(command.Quantity, ct);
                }

                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace RecheckOnOneBranchOnly
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (command.Quantity > 1 && !await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(command.Quantity, ct);
                return true;
            }
        }
    }

    namespace InOneCaseOfASwitchBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                switch (command.Quantity)
                {
                    case 1:
                    case 2:
                        break;
                    case 3:
                        await quota.ReserveAsync(3, ct);
                        break;
                }

                return await membership.RecheckAsync(ct);
            }
        }
    }

    namespace InALoopBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                for (var i = 0; i < command.Quantity; i++)
                {
                    await quota.ReserveAsync(i, ct);
                    if (!await membership.RecheckAsync(ct))
                    {
                        return Error.Forbidden;
                    }
                }

                return true;
            }
        }
    }

    namespace RecheckInALoopOnly
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                for (var i = 0; i < command.Quantity; i++)
                {
                    if (!await membership.RecheckAsync(ct))
                    {
                        return Error.Forbidden;
                    }
                }

                await quota.ReserveAsync(command.Quantity, ct); // the loop may run no round
                return true;
            }
        }
    }

    namespace InFinallyBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                try
                {
                    return await membership.RecheckAsync(ct);
                }
                finally
                {
                    await quota.ReleaseAsync(command.Quantity, ct);
                }
            }
        }
    }

    namespace InCatchBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                try
                {
                    return await membership.RecheckAsync(ct);
                }
                catch (InvalidOperationException)
                {
                    await quota.ReleaseAsync(command.Quantity, ct);
                    throw;
                }
            }
        }
    }

    namespace InAFilterBefore
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                try
                {
                    return await membership.RecheckAsync(ct);
                }
                catch (InvalidOperationException) when (quota.ReleaseAsync(command.Quantity, ct).IsCompleted)
                {
                    return false;
                }
            }
        }
    }

    namespace AfterASwallowedException
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                try
                {
                    if (!await membership.RecheckAsync(ct))
                    {
                        return Error.Forbidden;
                    }
                }
                catch (InvalidOperationException)
                {
                }

                await quota.ReserveAsync(command.Quantity, ct);
                return true;
            }
        }
    }

    namespace WithoutAnyRecheck
    {
        internal sealed class Handler(IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => (await quota.ReserveAsync(command.Quantity, ct)).Used > 0;
        }
    }

    namespace EverywhereAfterTheRecheck
    {
        /// <summary>Correct: the same places after the re-check.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await Task.Yield();
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                for (var i = 0; i < command.Quantity; i++)
                {
                    try
                    {
                        await quota.ReserveAsync(i, ct);
                    }
                    catch (InvalidOperationException) when (quota.ReleaseAsync(i, ct).IsCompleted)
                    {
                        await quota.ReleaseAsync("catch", ct);
                    }
                    finally
                    {
                        await quota.ReleaseAsync("finally", ct);
                    }
                }

                switch (command.Quantity)
                {
                    case 1:
                        await quota.ReleaseAsync(1, ct);
                        break;
                    case 2:
                    case 3:
                        await quota.ReleaseAsync(2, ct);
                        break;
                }

                return command.Quantity > 3 ? (await quota.ReserveAsync(4, ct)).Used > 0 : true;
            }
        }
    }

    namespace RecheckInEveryCase
    {
        /// <summary>Correct: every path has its re-check, none is common to all.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = command.Quantity switch
                {
                    1 => await membership.RecheckAsync(ct),
                    2 or 3 => await membership.RecheckAsync(ct).ConfigureAwait(false),
                    _ => await membership.RecheckAsync(CancellationToken.None),
                };
                if (!allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(command.Quantity, ct);
                return true;
            }
        }
    }
}
