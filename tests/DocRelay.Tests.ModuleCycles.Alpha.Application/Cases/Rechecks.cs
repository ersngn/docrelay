using System.Runtime.CompilerServices;

namespace DocRelay.Tests.ModuleCycles.Alpha.Application.Cases
{
    // Matrix row M33: only a re-check that is awaited directly, and whose answer is read before the port call, counts.

    namespace NamedButNotCalled
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                Func<CancellationToken, Task<bool>> recheck = membership.RecheckAsync;
                await quota.ReserveAsync(1, ct);
                return await recheck(ct);
            }
        }
    }

    namespace AwaitedLater
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var recheck = membership.RecheckAsync(ct);
                await quota.ReserveAsync(1, ct);
                return await recheck;
            }
        }
    }

    namespace AwaiterAskedLater
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var awaiter = membership.RecheckAsync(ct).GetAwaiter();
                await quota.ReserveAsync(1, ct);
                return awaiter.GetResult();
            }
        }
    }

    namespace AskedOnlyIfCompleted
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var awaiter = membership.RecheckAsync(ct).GetAwaiter();
                if (awaiter.IsCompleted && !awaiter.GetResult())
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AwaitedAsAPlainTask
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await (Task)membership.RecheckAsync(ct);
                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnotherTaskAwaited
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var other = Task.FromResult(true);
                var recheck = membership.RecheckAsync(ct);
                if (!await other)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return recheck.IsCompleted;
            }
        }
    }

    namespace AwaitedTogether
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var answers = await Task.WhenAll(membership.RecheckAsync(ct), Task.FromResult(true));
                if (!answers[0])
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AwaitedWithATimeLimit
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct).WaitAsync(TimeSpan.FromSeconds(1), ct))
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AwaitedThroughAnOwnExtension
    {
        internal static class Extensions
        {
            public static ConfiguredTaskAwaitable<T> ConfigureAwait<T>(this Task<T> task, string how) => Task.FromResult(default(T)!).ConfigureAwait(how.Length > 0);
        }

        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct).ConfigureAwait("later"))
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace WaitedFor
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                if (!membership.RecheckAsync(ct).Result)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AwaitedInALaterTry
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var recheck = membership.RecheckAsync(ct);
                try
                {
                    if (!await recheck)
                    {
                        return Error.Forbidden;
                    }
                }
                catch (InvalidOperationException)
                {
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerThrownAway
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                await membership.RecheckAsync(ct);
                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerOverwritten
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = await membership.RecheckAsync(ct);
                allowed = command.Quantity > 0;
                if (!allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerOverwrittenByOut
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = await membership.RecheckAsync(ct);
                if (bool.TryParse("true", out allowed) && !allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerOverwrittenByALocalFunction
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = await membership.RecheckAsync(ct);
                Loosen();
                if (!allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;

                void Loosen() => allowed |= command.Quantity > 0;
            }
        }
    }

    namespace AnswerOverwrittenInFinally
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = false;
                try
                {
                    allowed = await membership.RecheckAsync(ct);
                }
                finally
                {
                    allowed |= command.Quantity > 0;
                }

                if (!allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerOnlyCopied
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var answer = await membership.RecheckAsync(ct);
                var copy = answer;
                await quota.ReserveAsync(1, ct);
                return copy && answer;
            }
        }
    }

    namespace AnswerPutIntoAField
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private bool _allowed;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                _allowed = await membership.RecheckAsync(ct);
                if (!_allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerPutIntoAParameterOfTheClass
    {
        internal sealed class Handler(IMembership membership, IQuota quota, bool allowed) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                allowed = await membership.RecheckAsync(ct); // a field of the class, although it looks like a parameter
                if (!allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerPutIntoAProperty
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private bool Allowed { get; set; }

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                Allowed = await membership.RecheckAsync(ct);
                await quota.ReserveAsync(1, ct);
                return Allowed;
            }
        }
    }

    namespace AnswerPutIntoAnObject
    {
        internal sealed record Receipt(int Quantity, bool Allowed);

        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var receipt = new Receipt(command.Quantity, await membership.RecheckAsync(ct));
                await quota.ReserveAsync(receipt.Quantity, ct);
                return receipt.Allowed;
            }
        }
    }

    namespace AnswerWrittenThroughAReference
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            private bool _allowed;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var answer = await membership.RecheckAsync(ct);
                ref var place = ref _allowed;
                place = answer;
                await quota.ReserveAsync(1, ct);
                return _allowed;
            }
        }
    }

    namespace AnswerReadAfterThePortCall
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = await membership.RecheckAsync(ct);
                await quota.ReserveAsync(1, ct);
                return allowed ? true : Error.Forbidden;
            }
        }
    }

    namespace AnswerReadOnOneBranchOnly
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = await membership.RecheckAsync(ct);
                if (command.Quantity > 1 && !allowed)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerWaitsDuringThePortCall
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            // The answer lies on the evaluation stack while the port is called for the second argument. Only then is it read.
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => Both(await membership.RecheckAsync(ct), quota.ReleaseAsync(1, ct));

            private static bool Both(bool allowed, Task released) => allowed && released.IsCompleted;
        }
    }

    namespace AnswerHandedToOwnCode
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct) => await GoAsync(await membership.RecheckAsync(ct), ct);

            private async Task<Result<bool>> GoAsync(bool allowed, CancellationToken ct)
            {
                await quota.ReserveAsync(1, ct); // nobody has looked at the answer yet
                return allowed ? true : Error.Forbidden;
            }
        }
    }

    namespace AnswerIsOnlyTheArgument
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var count = await CountAsync(ct);
                await quota.ReserveAsync(count, ct); // the port call itself does not read the answer before the port call
                return true;
            }

            private async Task<int> CountAsync(CancellationToken ct) => await membership.RecheckAsync(ct) ? 1 : 0;
        }
    }

    namespace AnswerLeftInItsTuple
    {
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var (_, why) = await CheckAsync(ct); // a copy of another member is no reading
                await quota.ReserveAsync(1, ct);
                return why is null;
            }

            private async Task<(bool Allowed, string? Why)> CheckAsync(CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return (false, "denied");
                }

                return (true, null);
            }
        }
    }

    namespace AnswerRead
    {
        /// <summary>Correct: every form that counts.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>, ICommandHandler<Accept, bool>, IIdempotentHandler<Reserve, bool>
        {
            private readonly bool _continue = true;

            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var denied = !await membership.RecheckAsync(ct).ConfigureAwait(_continue);
                if (denied)
                {
                    return Error.Forbidden;
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }

            public async Task<Result<bool>> HandleAsync(Accept command, CancellationToken ct)
            {
                var (allowed, why) = await CheckAsync(ct);
                if (!allowed)
                {
                    return new Error(why!);
                }

                await quota.ReserveAsync(1, ct);
                return true;
            }

            public IdempotencyReceipt CreateReceipt(bool result) => new(null, 200);

            public async Task<Result<bool>> ReplayAsync(Reserve command, IdempotencyReceipt receipt, CancellationToken ct) => await membership.RecheckNowAsync(ct) switch
            {
                true => (await quota.ReserveAsync(1, ct)).Used > 0,
                false => Error.Forbidden,
            };

            private async Task<(bool Allowed, string? Why)> CheckAsync(CancellationToken ct)
            {
                if (!await membership.RecheckAsync(ct))
                {
                    return (false, "denied");
                }

                return (true, null);
            }
        }
    }

    namespace AnswerOnlyLogged
    {
        /// <summary>A known limit (design §7): a call that only logs the answer counts as reading it.</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var allowed = await membership.RecheckAsync(ct);
                Console.WriteLine(allowed);
                await quota.ReserveAsync(1, ct);
                return true;
            }
        }
    }

    namespace AnswerOnlyCollected
    {
        /// <summary>A known limit (design §7).</summary>
        internal sealed class Handler(IMembership membership, IQuota quota) : ICommandHandler<Reserve, bool>
        {
            public async Task<Result<bool>> HandleAsync(Reserve command, CancellationToken ct)
            {
                var answers = new List<bool>();
                answers.Add(await membership.RecheckAsync(ct));
                await quota.ReserveAsync(1, ct);
                return answers.Count > 0;
            }
        }
    }
}
