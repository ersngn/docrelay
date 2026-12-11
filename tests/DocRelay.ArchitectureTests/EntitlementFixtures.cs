using DocRelay.Billing.Contracts;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;

// ENT-00 T-10 fixtures: one shape per accepted or rejected call site of IEntitlementQuery.CheckAsync. Never executed; read as IL
// by EntitlementArchitectureTests so the ARCH-E3 predicate is proven non-vacuous. Not production code.
namespace DocRelay.ArchitectureTests.EntitlementFixtures;

internal sealed record FxCommand : ICommand<int>;

internal sealed record FxQuery : IQuery<int>;

internal sealed record FxEvent;

/// <summary>Accepted: the check directly in a command handler's HandleAsync.</summary>
internal sealed class DirectHandler(IEntitlementQuery entitlements) : ICommandHandler<FxCommand, int>
{
    public async Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.InviteMember, cancellationToken) is EntitlementDecision.Granted ? 1 : 0;
}

/// <summary>Accepted: a helper reached only from a command HandleAsync (the C01 writer pattern).</summary>
internal sealed class HelperGate(IEntitlementQuery entitlements)
{
    public async Task<bool> GateAsync(CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.CreateBatch, cancellationToken) is EntitlementDecision.Granted;
}

internal sealed class HelperHandler(HelperGate gate) : ICommandHandler<FxCommand, int>
{
    public async Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        await gate.GateAsync(cancellationToken) ? 1 : 0;
}

/// <summary>Rejected: a helper shared by HandleAsync and ReplayAsync.</summary>
internal sealed class SharedGate(IEntitlementQuery entitlements)
{
    public async Task<bool> GateAsync(CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.SendCollection, cancellationToken) is EntitlementDecision.Granted;
}

internal sealed class SharedHandler(SharedGate gate) : ICommandHandler<FxCommand, int>, IIdempotentHandler<FxCommand, int>
{
    public async Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        await gate.GateAsync(cancellationToken) ? 1 : 0;

    public IdempotencyReceipt CreateReceipt(int result) => new(null, 201);

    public async Task<Result<int>> ReplayAsync(FxCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        await gate.GateAsync(cancellationToken) ? 1 : 0;
}

/// <summary>Rejected: a helper reached only through an interface (no resolvable caller).</summary>
internal interface IGate
{
    Task<bool> GateAsync(CancellationToken cancellationToken);
}

internal sealed class Gate(IEntitlementQuery entitlements) : IGate
{
    public async Task<bool> GateAsync(CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.ReopenCollection, cancellationToken) is EntitlementDecision.Granted;
}

internal sealed class InterfaceHandler(IGate gate) : ICommandHandler<FxCommand, int>
{
    public async Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        await gate.GateAsync(cancellationToken) ? 1 : 0;
}

/// <summary>Rejected: an authorizer (outside the transaction).</summary>
internal sealed class Authorizer(IEntitlementQuery entitlements) : IRequestAuthorizer<FxCommand>
{
    public async Task<AuthorizationDecision> AuthorizeAsync(FxCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.AcceptInvitation, cancellationToken) is EntitlementDecision.Granted
            ? AuthorizationDecision.Allow()
            : AuthorizationDecision.Deny(Error.Forbidden);
}

/// <summary>Rejected: a query handler.</summary>
internal sealed class QueryHandler(IEntitlementQuery entitlements) : IQueryHandler<FxQuery, int>
{
    public async Task<Result<int>> HandleAsync(FxQuery query, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.InitializeUpload, cancellationToken) is EntitlementDecision.Granted ? 1 : 0;
}

/// <summary>Rejected: an integration-event handler.</summary>
internal sealed class EventHandler(IEntitlementQuery entitlements) : IIntegrationEventHandler<FxEvent>
{
    public async Task<Result<bool>> HandleAsync(IntegrationEventContext context, FxEvent payload, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.RetryBatchItems, cancellationToken) is EntitlementDecision.Granted;
}

/// <summary>Rejected: an Infrastructure type (the predicate's assembly classifier treats "Infrastructure*" fixtures as such).</summary>
internal sealed class InfrastructureGate(IEntitlementQuery entitlements)
{
    public async Task<bool> GateAsync(CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.CreateCheckout, cancellationToken) is EntitlementDecision.Granted;
}

internal sealed class InfrastructureHandler(InfrastructureGate gate) : ICommandHandler<FxCommand, int>
{
    public async Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        await gate.GateAsync(cancellationToken) ? 1 : 0;
}

/// <summary>Rejected (security review m2): a ReplayAsync that HandleAsync also calls; the pipeline dispatches it directly too.</summary>
internal sealed class ReplayViaHandleHandler(IEntitlementQuery entitlements)
    : ICommandHandler<FxCommand, int>, IIdempotentHandler<FxCommand, int>
{
    public Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        ReplayAsync(command, new IdempotencyReceipt(null, 201), cancellationToken);

    public IdempotencyReceipt CreateReceipt(int result) => new(null, 201);

    public async Task<Result<int>> ReplayAsync(FxCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.SendCollection, cancellationToken) is EntitlementDecision.Granted ? 1 : 0;
}

/// <summary>Rejected (security review m2): an authorizer that HandleAsync also calls; the pipeline runs it before the transaction.</summary>
internal sealed class CalledAuthorizer(IEntitlementQuery entitlements) : IRequestAuthorizer<FxCommand>
{
    public async Task<AuthorizationDecision> AuthorizeAsync(FxCommand request, ICurrentActor actor, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.InviteMember, cancellationToken) is EntitlementDecision.Granted
            ? AuthorizationDecision.Allow()
            : AuthorizationDecision.Deny(Error.Forbidden);
}

internal sealed class AuthorizerViaHandleHandler(CalledAuthorizer authorizer, ICurrentActor actor) : ICommandHandler<FxCommand, int>
{
    public async Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        (await authorizer.AuthorizeAsync(command, actor, cancellationToken)).IsAllowed ? 1 : 0;
}

internal sealed record FxBootstrap : ICommand<int>, IWorkspaceBootstrapRequest;

/// <summary>Rejected (security review m1): the bootstrap request's handler owns its (standalone) transactions.</summary>
internal sealed class BootstrapHandler(IEntitlementQuery entitlements) : ICommandHandler<FxBootstrap, int>
{
    public async Task<Result<int>> HandleAsync(FxBootstrap command, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.CreateBatch, cancellationToken) is EntitlementDecision.Granted ? 1 : 0;
}

/// <summary>Rejected (security confirmation Nit 1): a bootstrap handler reached from an ordinary command's HandleAsync.</summary>
internal sealed class CalledBootstrapHandler(IEntitlementQuery entitlements) : ICommandHandler<FxBootstrap, int>
{
    public async Task<Result<int>> HandleAsync(FxBootstrap command, CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.InitializeUpload, cancellationToken) is EntitlementDecision.Granted ? 1 : 0;
}

internal sealed class ViaBootstrapHandler(CalledBootstrapHandler bootstrap) : ICommandHandler<FxCommand, int>
{
    public Task<Result<int>> HandleAsync(FxCommand command, CancellationToken cancellationToken) =>
        bootstrap.HandleAsync(new FxBootstrap(), cancellationToken);
}

/// <summary>
/// Rejected only by the root rule: a plain method with no caller and no interface (an entry point the analysis cannot place
/// under a command HandleAsync). It keeps the root rule independently proven next to the interface-member rule.
/// </summary>
internal sealed class OrphanGate(IEntitlementQuery entitlements)
{
    public async Task<bool> GateAsync(CancellationToken cancellationToken) =>
        await entitlements.CheckAsync(EntitlementDimension.AcceptInvitation, cancellationToken) is EntitlementDecision.Granted;
}
