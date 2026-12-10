using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Workspaces.Contracts;
using DocRelay.Workspaces.Domain.Workspaces;

namespace DocRelay.Workspaces.Application.Bootstrap;

/// <summary>
/// Phases B and C of the workspace bootstrap (ADR-015 §5 with Amendment A9, owner decision D-21). The handler owns both
/// boundaries; <c>TransactionBehavior</c> skips exactly this request type.
/// <list type="bullet">
/// <item><b>Replay:</b> one read of the workspace and the caller's membership in the entered scope; it must still be the
/// active owner of an active workspace.</item>
/// <item><b>Create (phase B):</b> one tenant transaction writes the registry row (first, flushed), the owner membership, the
/// settings and the two outbox events, or nothing. A registry row that already exists (SQLSTATE 23505 on the registry
/// insert only) means another attempt of the same reservation committed it: rollback and 409 <c>OPERATION_IN_PROGRESS</c>
/// with <c>Retry-After</c> (R8); the same-key retry then replays. There is no second scope entry and no re-dispatch.</item>
/// <item><b>Phase C:</b> only after the executor verified the phase B commit, a short control-plane transaction marks the
/// reservation completed, fenced by the lease token. It runs without the request's cancellation and never turns the
/// verified creation into an error; phase A repairs a lost phase C (R5).</item>
/// </list>
/// </summary>
public sealed class CreateWorkspaceHandler(
    WorkspaceBootstrapState state,
    ITenantUnitOfWork unitOfWork,
    IWorkspaceStore store,
    IOutbox outbox,
    IControlPlaneTransaction controlPlane,
    ICreationReservationStore reservations,
    IWorkspaceBootstrapLog log,
    WorkspaceBootstrapOptions options) : ICommandHandler<CreateWorkspaceCommand, CreatedWorkspace>
{
    public async Task<Result<CreatedWorkspace>> HandleAsync(CreateWorkspaceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var mode = state.Mode ?? throw new InvalidOperationException("The bootstrap authorizer did not record an outcome.");
        if (!unitOfWork.IsAvailable)
        {
            return new Error(ErrorCodes.ServiceUnavailable);
        }

        if (mode == BootstrapMode.Replay)
        {
            var current = await unitOfWork.ExecuteAsync(async ct =>
                TransactionOutcome.Rollback(await store.ReadAsync(state.WorkspaceId, state.UserId, ct).ConfigureAwait(false)),
                cancellationToken).ConfigureAwait(false);
            return IsActiveOwner(current) ? new CreatedWorkspace(current!) : Error.NotFound;
        }

        var created = await unitOfWork.ExecuteAsync(ct => CreateAsync(command, ct), cancellationToken).ConfigureAwait(false);
        if (created is null)
        {
            log.CreationRaceLost(state.WorkspaceId);
            state.AskToRetryAfter(options.InProgressRetryAfter);
            return new Error(ErrorCodes.OperationInProgress);
        }

        await CompleteReservationAsync(command.IdempotencyKey).ConfigureAwait(false);
        return new CreatedWorkspace(created);
    }

    private async Task<TransactionOutcome<WorkspaceDetails?>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct)
    {
        var name = command.NormalizedName;
        var country = command.BillingCountry!;
        var workspace = new NewWorkspace(
            state.WorkspaceId, name, WorkspaceSlug.Create(name, state.WorkspaceId), command.Locale!, command.TimeZone!, country,
            WorkspaceRules.CurrencyFor(country), WorkspaceRules.UnassignedRegion, Guid.CreateVersion7(), state.UserId, Guid.CreateVersion7());

        if (await store.InsertAsync(workspace, ct).ConfigureAwait(false) == WorkspaceInsertResult.AlreadyExists)
        {
            return TransactionOutcome.Rollback<WorkspaceDetails?>(null);
        }

        var details = await store.ReadAsync(state.WorkspaceId, state.UserId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The workspace just written is not readable in its own scope.");
        var metadata = new IntegrationEventMetadata(state.WorkspaceId, details.Version, CorrelationId: state.ReservationId);
        var occurredAt = DateTimeOffset.UtcNow;
        await outbox.EnqueueAsync(new WorkspaceCreated(state.WorkspaceId, state.UserId, occurredAt), metadata, ct).ConfigureAwait(false);
        await outbox.EnqueueAsync(
            new AuditRequested(AuditRequested.WorkspaceCreatedAction, state.WorkspaceId, state.UserId, "workspace", state.WorkspaceId, occurredAt),
            metadata, ct).ConfigureAwait(false);
        return TransactionOutcome.Commit<WorkspaceDetails?>(details);
    }

    private async Task CompleteReservationAsync(string idempotencyKey)
    {
        try
        {
            var completed = await controlPlane.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(state.UserId), async ct =>
            {
                // The row lock first, then the database clock: completed_at is the time of the completion itself, after
                // any wait for a concurrent phase A (never the transaction start). The lease token still fences the update.
                _ = await reservations.FindForUpdateAsync(state.UserId, idempotencyKey, ct).ConfigureAwait(false);
                var now = await reservations.NowAsync(ct).ConfigureAwait(false);
                return TransactionOutcome.Commit(
                    await reservations.CompleteAsync(state.ReservationId, state.UserId, state.LeaseToken, now, ct).ConfigureAwait(false));
            }, CancellationToken.None).ConfigureAwait(false);
            if (!completed)
            {
                log.CompletionFenceMissed(state.ReservationId);
            }
        }
#pragma warning disable CA1031 // phase C is best effort: the creation is verified and committed; phase A repairs a lost completion
        catch (Exception error)
#pragma warning restore CA1031
        {
            log.CompletionFailed(state.ReservationId, error.GetType().Name);
        }
    }

    private static bool IsActiveOwner(WorkspaceDetails? details) =>
        details is { Role: WorkspaceWireValues.Owner, MembershipStatus: WorkspaceWireValues.Active, Status: WorkspaceWireValues.Active };
}
