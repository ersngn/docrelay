namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix rows M25 and M47: correct or faulty only together with the rows that a test puts into the entry; and M48: what the check cannot resolve.

    namespace OneHandler
    {
        /// <summary>Correct, if its row is.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace HandlerWithoutAPort
    {
        internal sealed class Handler(IMembership membership) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct);
        }
    }

    namespace StoreReadAsRecheck
    {
        internal interface IMembers
        {
            Task<bool> FindAsync(CancellationToken cancellationToken);
        }

        internal sealed class Handler(IMembers members, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await members.FindAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace TwoHandlers
    {
        /// <summary>Accepts an invitation: there is no membership yet, so the invitation is its re-check.</summary>
        internal sealed class AcceptHandler(IInvitation invitation, IQuota quota) : ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => await invitation.LockAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }

        internal sealed class ReserveHandler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace RecheckOfAnotherHandler
    {
        /// <summary>Locks the invitation, which is approved for the handler that accepts it, not for this one.</summary>
        internal sealed class Handler(IInvitation invitation, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await invitation.LockAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace RestrictedRecheckFirst
    {
        /// <summary>Takes a lock of Beta that is approved for another handler, and only then re-checks the membership.</summary>
        internal sealed class Handler(IMembership membership, IInvitation invitation, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await invitation.LockAsync(ct))
                {
                    return Error.NotFound;
                }

                return await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
            }
        }
    }

    namespace RestrictedRecheckAfterTheMembership
    {
        /// <summary>Correct: for this handler the lock is a port call like any other one.</summary>
        internal sealed class Handler(IMembership membership, IInvitation invitation) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && await invitation.LockAsync(ct);
        }
    }

    namespace RestrictedRecheckInAHelper
    {
        internal sealed class Helper(IInvitation invitation)
        {
            public Task<bool> LockAsync(CancellationToken ct) => invitation.LockAsync(ct);
        }
    }

    namespace OneRecheckPerCase
    {
        internal sealed class Handler(IMembership membership, IInvitation invitation, IQuota quota) : ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct)
            {
                if (command.Key.Length > 0)
                {
                    if (!await invitation.LockAsync(ct))
                    {
                        return Error.NotFound;
                    }
                }
                else if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace ReplayCallsThePort
    {
        /// <summary>Needs a row of its own for the replay.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, IIdempotentHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;

            public IdempotencyReceipt CreateReceipt(bool result) => new(null, 200);

            public async Task<Result<bool>> ReplayAsync(Reserve command, IdempotencyReceipt receipt, CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    namespace OverloadOfTheHandlerMethod
    {
        /// <summary>Two handler methods with the same name: a row counts for one signature.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, ICommandHandler<Accept, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;

            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }

    // ---------- M47: exceptions ----------

    namespace OneJob
    {
        internal sealed class Job(IQuota quota) : IDatabaseJobHandler
        {
            public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken ct)
            {
                await quota.ReleaseAsync("one", ct);
                return true;
            }

            public Task ApplyAsync(int other) => Task.CompletedTask;
        }
    }

    namespace OneExternalJob
    {
        internal sealed class Job(IQuota quota) : IExternalJobHandler
        {
            public Task<ExternalStepPreparation> PrepareAsync(ExternalJobContext job, CancellationToken ct) => Task.FromResult<ExternalStepPreparation>(null!);

            public async Task<ExternalStepResult> RecordAsync(ExternalJobContext job, ExternalStepResult? result, CancellationToken ct)
            {
                await quota.ReleaseAsync("external", ct);
                return result!;
            }
        }
    }

    namespace HandlersThatNeedNoRow
    {
        /// <summary>Correct: §2.6 does not bind an authorizer or an event handler.</summary>
        internal sealed class Authorizer(IQuota quota) : IRequestAuthorizer<Reserve>
        {
            public async Task<AuthorizationDecision> AuthorizeAsync(Reserve request, ICurrentActor actor, CancellationToken ct) =>
                (await quota.ReserveAsync(0, ct)).Used > 0 ? AuthorizationDecision.Allow() : AuthorizationDecision.Deny(Error.Forbidden);
        }

        internal sealed class Consumer(IQuota quota) : IIntegrationEventHandler<string>
        {
            public async Task<Result<bool>> HandleAsync(IntegrationEventContext context, string payload, CancellationToken ct) => (await quota.ReserveAsync(0, ct)).Used > 0;
        }
    }

    namespace JobAndCommandShareCode
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, IDatabaseJobHandler
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await ReleaseAsync(ct);
                return await membership.RecheckAsync(ct);
            }

            public async Task<Result<bool>> ApplyAsync(JobRow job, CancellationToken ct)
            {
                await ReleaseAsync(ct);
                return true;
            }

            private Task ReleaseAsync(CancellationToken ct) => quota.ReleaseAsync("shared", ct);
        }
    }

    // ---------- M48: what cannot be resolved ----------

    namespace BehindAFalseConstant
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return Error.Forbidden;
                }

                const bool twice = false;
                if (twice)
                {
                    await Task.Yield(); // the compiler keeps what follows, but only its resume jump leads there
                    await quota.ReserveAsync(1, ct);
                }

                await quota.ReserveAsync(2, ct);
                return true;
            }
        }
    }

    namespace PrivateMethodIsMissing
    {
        /// <summary>The test takes the private method out of the model.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await LostAsync(ct);
                return await membership.RecheckAsync(ct) && (await quota.ReserveAsync(1, ct)).Used > 0;
            }

            private Task LostAsync(CancellationToken ct) => quota.ReleaseAsync(1, ct);
        }
    }

    namespace HandlerMethodIsMissing
    {
        /// <summary>The test takes the handler method out of the model.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await membership.RecheckAsync(ct) && await KeptAsync(ct);

            private async Task<bool> KeptAsync(CancellationToken ct) => (await quota.ReserveAsync(1, ct)).Used > 0;
        }
    }
}
