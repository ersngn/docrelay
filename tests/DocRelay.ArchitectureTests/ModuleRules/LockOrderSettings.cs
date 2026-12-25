using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>A re-check of the closed list. One that is not about the membership names the only handler methods it is approved for.</summary>
internal sealed record FinalRecheck(string Member, IReadOnlyList<string>? OnlyFor = null);

/// <summary>
/// The interfaces that the lock-order check knows, and the closed lists (Amendment A2.4). A new row is a reviewed change, like one of the allow-list.
/// </summary>
internal sealed record LockOrderSettings
{
    /// <summary>Handlers of commands: a port call needs a re-check first.</summary>
    public required IReadOnlySet<TypeId> CommandHandlers { get; init; }

    /// <summary>Handlers that §2.6 does not bind: queries, authorizers and events.</summary>
    public required IReadOnlySet<TypeId> FreeHandlers { get; init; }

    /// <summary>Handlers of jobs: a port call needs an exception.</summary>
    public required IReadOnlySet<TypeId> JobHandlers { get; init; }

    public required IReadOnlySet<TypeId> Dispatchers { get; init; }

    /// <summary>The members that run a delegate at once, as declaring type and name.</summary>
    public required IReadOnlySet<(TypeId Type, string Member)> Executors { get; init; }

    public required IReadOnlyList<FinalRecheck> Rechecks { get; init; }

    /// <summary>
    /// The closed lists for the modules of this repository. Every re-check here refuses to run without an active unit of work, and only its owner
    /// implements it. <c>LockMembershipAsync</c> is an internal port of Workspaces, so only its handlers can use it.
    /// </summary>
    public static LockOrderSettings Production { get; } = new()
    {
        CommandHandlers = Ids(typeof(ICommandHandler<,>), typeof(IIdempotentHandler<,>)),
        FreeHandlers = Ids(typeof(IQueryHandler<,>), typeof(IRequestAuthorizer<>), typeof(IIntegrationEventHandler<>)),
        JobHandlers = Ids(typeof(IDatabaseJobHandler), typeof(IExternalJobHandler)),
        Dispatchers = Ids(typeof(IDispatcher), typeof(Dispatcher)),
        Executors = new HashSet<(TypeId, string)>
        {
            (TypeId.Of(typeof(ITenantUnitOfWork)), nameof(ITenantUnitOfWork.ExecuteAsync)),
            (TypeId.Of(typeof(IControlPlaneTransaction)), nameof(IControlPlaneTransaction.ExecuteAsync)),
            (TypeId.Of(typeof(TenantTransactionExtensions)), nameof(TenantTransactionExtensions.ExecuteInTenantTransactionAsync)),
        },
        Rechecks =
        [
            new("DocRelay.Workspaces.Contracts.IWorkspaceMembershipGuard.RevalidateWriteAsync(System.Threading.CancellationToken):System.Threading.Tasks.Task`1<DocRelay.Workspaces.Contracts.MembershipGuardResult>"),
            new("DocRelay.Workspaces.Application.IWorkspaceStore.LockMembershipAsync(System.Guid,System.Guid,System.Threading.CancellationToken):System.Threading.Tasks.Task`1<DocRelay.Workspaces.Application.LockedMembership>"),
        ],
    };

    public bool IsHandler(TypeId type) => CommandHandlers.Contains(type) || FreeHandlers.Contains(type) || JobHandlers.Contains(type);

    public bool Executes(MemberUse member) => Executors.Contains((member.DeclaringType.Id, member.Name));

    private static HashSet<TypeId> Ids(params Type[] types) => [.. types.Select(TypeId.Of)];
}
