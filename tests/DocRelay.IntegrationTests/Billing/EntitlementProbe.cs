using System.Collections.Concurrent;
using DocRelay.Audit.Contracts;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Endpoints.Http;
using DocRelay.BuildingBlocks.Endpoints.Modules;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Workspaces.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// TEST-ONLY gated probe (ENT-00, the ENT-00 evidence record §8; ADR-015 A9.5 "§10.37 PLAN_RESTRICTED"). It is registered and
/// mapped only by <see cref="Api.TestApiHost"/>, never by the production <c>ApiModuleCatalog</c>, the Worker or openapi.yaml.
/// It exercises the real pipeline (sessions, CSRF, authorization, transaction, durable idempotency), the real in-transaction
/// membership re-check, the production Billing registration of the entitlement port, the real outbox and the real problem
/// mapping. All data is synthetic.
/// </summary>
internal sealed class EntitlementProbeEndpoints : IEndpointModule
{
    public const string Operation = "EntitlementProbe";

    public string Name => "EntitlementProbe";

    public void MapEndpoints(IEndpointRouteBuilder api) =>
        api.MapPost("/probe/workspaces/{workspaceId:guid}/gated/{operationName}", PostAsync).RequireIdempotencyKey();

    private static async Task<IResult> PostAsync(
        Guid workspaceId, string operationName, GatedProbeBody body, HttpContext http, IDispatcher dispatcher, CancellationToken ct)
    {
        if (!EntitlementDimension.All.Any(d => d.OperationName == operationName))
        {
            return ApiProblem.Result(Error.Validation([new FieldError("operationName", FieldErrorCodes.InvalidFormat)]));
        }

        var idempotency = IdempotencyKeys.Create(http, Operation, $"{workspaceId:D}/{operationName}", body);
        var result = await dispatcher.SendAsync(
            new GatedProbeCommand(workspaceId, operationName, body?.Variant ?? GatedProbeCommand.Default, idempotency), ct);
        return result.ToHttpResult(r => TypedResults.Created($"/api/v1/probe/workspaces/{workspaceId:D}/gated/{r.Id:D}", r));
    }
}

internal sealed record GatedProbeBody(string? Note, string? Variant);

internal sealed record GatedProbeResult(Guid Id);

internal sealed record GatedProbeCommand(Guid WorkspaceId, string OperationName, string Variant, IdempotencyRequest Idempotency)
    : ICommand<GatedProbeResult>, IIdempotentCommand
{
    public const string Default = "default";

    /// <summary>Writes the probe's outbox event before the entitlement check (T-03): a denial must roll it back.</summary>
    public const string EffectFirst = "effectFirst";

    /// <summary>Owner or Admin only (T-05): a Member gets 403 before any entitlement evaluation.</summary>
    public const string AdminOnly = "adminOnly";
}

/// <summary>An active member of an active workspace with a write-capable role (else 404 / 403), like the C01 write policy.</summary>
internal sealed class GatedProbeAuthorizer(IWorkspaceAccessQuery access) : IRequestAuthorizer<GatedProbeCommand>
{
    public async Task<AuthorizationDecision> AuthorizeAsync(GatedProbeCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var membership = await access.FindForCurrentUserAsync(request.WorkspaceId, cancellationToken);
        if (membership is not { IsActiveMemberOfActiveWorkspace: true })
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        if (!membership.MayWrite || (request.Variant == GatedProbeCommand.AdminOnly && membership.Role is not ("owner" or "admin")))
        {
            return AuthorizationDecision.Deny(Error.Forbidden);
        }

        return AuthorizationDecision.AllowWorkspace(request.WorkspaceId);
    }
}

/// <summary>
/// The approved order (ENT-00 §6.4): in-transaction membership re-check → entitlement check → effect. The replay re-runs the
/// re-check only: no entitlement check, no effect (OD-2).
/// </summary>
internal sealed class GatedProbeHandler(
    IWorkspaceMembershipGuard guard, IEntitlementQuery entitlements, IOutbox outbox, ICurrentActor actor, IWorkspaceScope scope)
    : ICommandHandler<GatedProbeCommand, GatedProbeResult>, IIdempotentHandler<GatedProbeCommand, GatedProbeResult>
{
    public const string Action = "probe.gated";

    public async Task<Result<GatedProbeResult>> HandleAsync(GatedProbeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await GuardAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        var dimension = EntitlementDimension.All.Single(d => d.OperationName == command.OperationName);
        var id = Guid.CreateVersion7();
        if (command.Variant == GatedProbeCommand.EffectFirst)
        {
            await EnqueueAsync(id, cancellationToken);
        }

        if (await entitlements.CheckAsync(dimension, cancellationToken) is not EntitlementDecision.Granted)
        {
            return new Error(ErrorCodes.PlanRestricted);
        }

        if (command.Variant != GatedProbeCommand.EffectFirst)
        {
            await EnqueueAsync(id, cancellationToken);
        }

        return new GatedProbeResult(id);
    }

    public IdempotencyReceipt CreateReceipt(GatedProbeResult result) => new(result?.Id, 201);

    public async Task<Result<GatedProbeResult>> ReplayAsync(GatedProbeCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (await GuardAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        return new GatedProbeResult(receipt.ResourceId!.Value);
    }

    private async Task<Error?> GuardAsync(CancellationToken cancellationToken) =>
        await guard.RevalidateWriteAsync(cancellationToken) switch
        {
            MembershipGuardResult.Allowed => null,
            MembershipGuardResult.Forbidden => Error.Forbidden,
            _ => Error.NotFound,
        };

    private Task EnqueueAsync(Guid id, CancellationToken cancellationToken) =>
        outbox.EnqueueAsync(
            new AuditRequested(Action, scope.WorkspaceId!.Value, Guid.Parse(actor.SubjectId!), "probe", id, DateTimeOffset.UtcNow),
            new IntegrationEventMetadata(id, 1, Guid.CreateVersion7()),
            cancellationToken);
}

/// <summary>What the controlled test provider answers (ENT-00 positive control and fault injection; never production).</summary>
internal enum ControlMode
{
    None,
    Granted,
    Throw,
    Undefined,
    Hold,
    TransactionProbe,
}

/// <summary>One per host: the controlled provider's mode and what it observed.</summary>
internal sealed class EntitlementControl
{
    public const string SecretDetail = "synthetic-provider-failure-detail-7f3a";

    public ControlMode Mode { get; set; } = ControlMode.None;

    public ConcurrentQueue<(bool Active, Guid? Workspace, string Dimension)> Seen { get; } = new();

    public TaskCompletionSource HoldEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SemaphoreSlim HoldRelease { get; } = new(0);

    private int _held;

    public bool TakeHold() => Interlocked.Exchange(ref _held, 1) == 0;

    /// <summary>T-01: the probe's own reservations the provider could see (uncommitted rows are visible only in their own transaction).</summary>
    public long? OwnReservationsSeen { get; set; }

    public string? WorkspaceSetting { get; set; }
}

/// <summary>
/// TEST-ONLY provider (replaces the production default only through <c>afterComposition</c>). It keeps the port's preconditions
/// (active unit of work, entered workspace) and answers as <see cref="EntitlementControl.Mode"/> says. In
/// <see cref="ControlMode.TransactionProbe"/> it reads through <see cref="BillingDbContext"/> joined to the command's transaction
/// (the way a B01 provider would) and records what that transaction can see (T-01).
/// </summary>
internal sealed class ControlledEntitlementQuery(
    ITenantUnitOfWork unitOfWork, IWorkspaceScope scope, EntitlementControl control, BillingDbContext billing) : IEntitlementQuery
{
    public async Task<EntitlementDecision> CheckAsync(EntitlementDimension dimension, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dimension);
        cancellationToken.ThrowIfCancellationRequested();
        control.Seen.Enqueue((unitOfWork.IsActive, scope.WorkspaceId, dimension.OperationName));
        if (!unitOfWork.IsActive || scope.WorkspaceId is null)
        {
            throw new InvalidOperationException("Entitlements are evaluated only inside the operation's tenant unit of work.");
        }

        switch (control.Mode)
        {
            case ControlMode.Granted:
                return EntitlementDecision.Granted;
            case ControlMode.Throw:
                throw new InvalidOperationException(EntitlementControl.SecretDetail);
            case ControlMode.Undefined:
                return (EntitlementDecision)2;
            case ControlMode.Hold:
                if (control.TakeHold())
                {
                    control.HoldEntered.TrySetResult();
                    await control.HoldRelease.WaitAsync(cancellationToken);
                }

                return EntitlementDecision.None;
            case ControlMode.TransactionProbe:
                var workspace = scope.WorkspaceId.Value;
                (control.OwnReservationsSeen, control.WorkspaceSetting) = await billing.ExecuteInTenantTransactionAsync(async ct =>
                {
                    var reservations = await billing.Database.SqlQueryRaw<long>(
                        "SELECT count(*) AS \"Value\" FROM messaging.idempotency_requests WHERE workspace_id = @workspace AND operation = @operation",
                        new NpgsqlParameter("workspace", workspace), new NpgsqlParameter("operation", EntitlementProbeEndpoints.Operation))
                        .SingleAsync(ct);
                    var setting = await billing.Database.SqlQueryRaw<string>(
                        "SELECT current_setting('app.workspace_id') AS \"Value\"").SingleAsync(ct);
                    return (reservations, setting);
                }, cancellationToken);
                return EntitlementDecision.Granted;
            default:
                return EntitlementDecision.None;
        }
    }
}

internal static class EntitlementProbeRegistration
{
    public static void AddEntitlementProbe(this IServiceCollection services)
    {
        services.AddCommandHandler<GatedProbeCommand, GatedProbeResult, GatedProbeHandler>();
        services.AddRequestAuthorizer<GatedProbeCommand, GatedProbeAuthorizer>();
    }
}
