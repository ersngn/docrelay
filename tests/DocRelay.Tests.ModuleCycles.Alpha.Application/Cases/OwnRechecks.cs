namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M34: own methods that stand for a re-check, like ContactWriter.GuardAsync. The tests list them in the entry.

    namespace OwnRecheckWithAnOpenEnd
    {
        internal sealed class Writer(IMembership membership)
        {
            public async Task<Error?> GuardAsync(int quantity, CancellationToken ct)
            {
                if (quantity == 0)
                {
                    return null; // allowed without asking
                }

                return await membership.RecheckAsync(ct) ? null : Error.Forbidden;
            }
        }

        internal sealed class Handler(Writer writer, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (await writer.GuardAsync(command.Quantity, ct) is { } denied)
                {
                    return denied;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace OwnRecheckCanBeOverridden
    {
        internal class Writer(IMembership membership)
        {
            public virtual async Task<bool> GuardAsync(CancellationToken ct) => await membership.RecheckAsync(ct);
        }

        internal sealed class Handler(Writer writer, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await writer.GuardAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace OwnRecheckGivesNoAnswer
    {
        internal sealed class Writer(IMembership membership)
        {
            public async Task GuardAsync(CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    throw new InvalidOperationException();
                }
            }
        }

        internal sealed class Handler(Writer writer, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await writer.GuardAsync(ct);
                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace OwnRecheckLeadsElsewhere
    {
        /// <summary>The entry says that it leads to the membership re-check; it asks for the invitation.</summary>
        internal sealed class Writer(IInvitation invitation)
        {
            public async Task<bool> GuardAsync(CancellationToken ct) => await invitation.LockAsync(ct);
        }

        internal sealed class Handler(Writer writer, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await writer.GuardAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace OwnRechecksInACircle
    {
        internal sealed class Writer
        {
            public async Task<bool> FirstAsync(CancellationToken ct) => await SecondAsync(ct);

            public async Task<bool> SecondAsync(CancellationToken ct) => await FirstAsync(ct);
        }

        internal sealed class Handler(Writer writer, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await writer.FirstAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace RestrictedRecheckBehindAnOwnOne
    {
        internal sealed class Writer(IInvitation invitation)
        {
            public async Task<bool> GuardAsync(CancellationToken ct) => await invitation.LockAsync(ct);
        }

        /// <summary>The invitation is approved for this one.</summary>
        internal sealed class AcceptHandler(Writer writer, IQuota quota) : ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => await writer.GuardAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }

        /// <summary>It is not approved for this one, also not through the own method.</summary>
        internal sealed class ReserveHandler(Writer writer, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await writer.GuardAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace RestrictedRecheckFirstBehindAnOwnOne
    {
        internal sealed class Writer(IInvitation invitation)
        {
            public async Task<bool> GuardAsync(CancellationToken ct) => await invitation.LockAsync(ct);
        }

        internal sealed class AcceptHandler(Writer writer, IQuota quota) : ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => await writer.GuardAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }

        /// <summary>Takes the lock that is not approved for it through the own method, and only then re-checks the membership.</summary>
        internal sealed class ReserveHandler(Writer writer, IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await writer.GuardAsync(ct))
                {
                    return Error.NotFound;
                }

                return await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
            }
        }
    }

    namespace OwnRecheckGivesTheLockAway
    {
        internal sealed class Writer(IInvitation invitation)
        {
            public Func<CancellationToken, Task<bool>>? Lock { get; private set; }

            public async Task<bool> GuardAsync(CancellationToken ct)
            {
                Lock = invitation.LockAsync; // anybody can call it
                return await invitation.LockAsync(ct);
            }
        }

        internal sealed class AcceptHandler(Writer writer, IQuota quota) : ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => await writer.GuardAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace OwnRechecks
    {
        /// <summary>
        /// Correct: the forms of ContactWriter.GuardAsync, a private one, a task that is returned, also as a ValueTask, and one that leads to
        /// another.
        /// </summary>
        internal sealed class Writer(IMembership membership)
        {
            public async Task<Error?> GuardAsync(CancellationToken ct) => await membership.RecheckAsync(ct).ConfigureAwait(false) switch
            {
                true => null,
                false => Error.Forbidden,
            };

            public async Task<Error?> GuardOwnerAsync(CancellationToken ct) => await GuardAsync(ct) ?? (await CheckAsync(ct) ? null : Error.NotFound);

            public Task<bool> CheckAsync(CancellationToken ct) => membership.RecheckAsync(ct);

            public ValueTask<bool> CheckNowAsync(CancellationToken ct) => new(membership.RecheckAsync(ct));
        }

        internal sealed class Handler(Writer writer, IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, ICommandHandler<Accept, bool>, IIdempotentHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (await writer.GuardOwnerAsync(ct) is { } denied)
                {
                    return denied;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }

            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => await writer.CheckNowAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;

            public IdempotencyReceipt CreateReceipt(bool result) => new(null, 200);

            public async Task<Result<bool>> ReplayAsync(Reserve command, IdempotencyReceipt receipt, CancellationToken ct) => await MayAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;

            private async Task<bool> MayAsync(CancellationToken ct) => await membership.RecheckAsync(ct);
        }
    }
}
