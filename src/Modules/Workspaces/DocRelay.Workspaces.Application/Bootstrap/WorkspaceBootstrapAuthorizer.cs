using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Application.Validation;
using DocRelay.Workspaces.Domain.Bootstrap;

namespace DocRelay.Workspaces.Application.Bootstrap;

/// <summary>
/// Phase A of the workspace bootstrap (ADR-015 §5 with Amendment A9 R1–R5): reserve or resolve the caller's (user, key)
/// in one control-plane transaction for the verified business user, commit, and only then allow the scope.
/// <list type="number">
/// <item>Business actor; a well-formed key; the <b>full</b> request validation (R2) — nothing is reserved for an invalid
/// request and it never counts against the limit.</item>
/// <item>Per-user advisory lock, then the reservation row <c>FOR UPDATE</c>, then the database clock (R1).</item>
/// <item>No row: the per-user limit (D-7), then a new reservation with a server-generated UUIDv7 and lease.</item>
/// <item>A row: <see cref="ReservationResolution"/> decides; replay and repair need the current active owner of an active workspace (ADR-015 §5, A9 R5).</item>
/// </list>
/// This is the only authorizer that writes, and only the caller's own reservation; it is the only producer of
/// <see cref="AuthorizationDecision.AllowWorkspaceBootstrap"/> and the only writer of <see cref="WorkspaceBootstrapState"/>.
/// </summary>
public sealed class WorkspaceBootstrapAuthorizer(
    ICreationReservationStore reservations,
    IMembershipDirectory directory,
    IControlPlaneTransaction transaction,
    IEnumerable<IRequestValidator<CreateWorkspaceCommand>> validators,
    WorkspaceBootstrapState state,
    WorkspaceBootstrapOptions options) : IRequestAuthorizer<CreateWorkspaceCommand>
{
    private enum Verdict
    {
        Create,
        Replay,
        InProgress,
        Conflict,
        NotFound,
        Limited,
    }

    private sealed record PhaseA(Verdict Verdict, Guid ReservationId = default, Guid WorkspaceId = default, Guid LeaseToken = default, TimeSpan RetryAfter = default);

    public async Task<AuthorizationDecision> AuthorizeAsync(CreateWorkspaceCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (WorkspaceActor.BusinessUserId(actor) is not { } userId)
        {
            return AuthorizationDecision.Deny(Error.Forbidden);
        }

        if (!IdempotencyRequest.IsValidKey(request.IdempotencyKey))
        {
            return AuthorizationDecision.Deny(Error.Validation([new FieldError("Idempotency-Key", FieldErrorCodes.InvalidFormat)]));
        }

        var errors = new List<FieldError>();
        foreach (var validator in validators)
        {
            errors.AddRange(await validator.ValidateAsync(request, cancellationToken).ConfigureAwait(false));
        }

        if (errors.Count > 0)
        {
            return AuthorizationDecision.Deny(Error.Validation(errors));
        }

        var settings = options;
        var fingerprint = request.Fingerprint();
        var outcome = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(userId), async ct =>
        {
            await reservations.LockUserAsync(userId, ct).ConfigureAwait(false);
            var existing = await reservations.FindForUpdateAsync(userId, request.IdempotencyKey, ct).ConfigureAwait(false);
            var now = await reservations.NowAsync(ct).ConfigureAwait(false);
            return existing is null
                ? await ReserveAsync(userId, request.IdempotencyKey, fingerprint, now, settings, ct).ConfigureAwait(false)
                : await ResolveAsync(userId, existing, fingerprint, now, settings, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        switch (outcome.Verdict)
        {
            case Verdict.Create:
                state.Record(BootstrapMode.Create, outcome.ReservationId, outcome.WorkspaceId, userId, outcome.LeaseToken);
                return AuthorizationDecision.AllowWorkspaceBootstrap(outcome.WorkspaceId);
            case Verdict.Replay:
                state.Record(BootstrapMode.Replay, outcome.ReservationId, outcome.WorkspaceId, userId, Guid.Empty);
                return AuthorizationDecision.AllowWorkspace(outcome.WorkspaceId);
            case Verdict.InProgress:
                state.AskToRetryAfter(settings.InProgressRetryAfter);
                return AuthorizationDecision.Deny(new Error(ErrorCodes.OperationInProgress));
            case Verdict.Limited:
                state.AskToRetryAfter(outcome.RetryAfter);
                return AuthorizationDecision.Deny(new Error(ErrorCodes.RateLimited));
            case Verdict.Conflict:
                return AuthorizationDecision.Deny(new Error(ErrorCodes.IdempotencyConflict));
            default:
                return AuthorizationDecision.Deny(Error.NotFound);
        }
    }

    private async Task<TransactionOutcome<PhaseA>> ReserveAsync(
        Guid userId, string key, byte[] fingerprint, DateTimeOffset now, WorkspaceBootstrapOptions settings, CancellationToken ct)
    {
        var (count, oldest) = await reservations.CountCreatedSinceAsync(userId, now - settings.ReplayWindow, ct).ConfigureAwait(false);
        if (count >= settings.MaxReservationsPerWindow)
        {
            var retryAfter = (oldest ?? now) + settings.ReplayWindow - now;
            return TransactionOutcome.Rollback(new PhaseA(Verdict.Limited, RetryAfter: retryAfter));
        }

        var reservation = new NewReservation(Guid.CreateVersion7(), userId, key, fingerprint, Guid.CreateVersion7(), Guid.NewGuid(),
            now + settings.LeaseDuration, now + settings.ReplayWindow);
        return await reservations.TryInsertAsync(reservation, ct).ConfigureAwait(false)
            ? TransactionOutcome.Commit(new PhaseA(Verdict.Create, reservation.Id, reservation.CreatedWorkspaceId, reservation.LeaseToken))
            : TransactionOutcome.Rollback(new PhaseA(Verdict.InProgress)); // impossible under the per-user lock; fail closed
    }

    private async Task<TransactionOutcome<PhaseA>> ResolveAsync(
        Guid userId, ReservationRecord existing, byte[] fingerprint, DateTimeOffset now, WorkspaceBootstrapOptions settings, CancellationToken ct)
    {
        var membership = await directory.FindAsync(userId, existing.CreatedWorkspaceId, ct).ConfigureAwait(false);
        var snapshot = new ReservationSnapshot(
            existing.Status switch
            {
                "pending" => ReservationStatus.Pending,
                "completed" => ReservationStatus.Completed,
                _ => ReservationStatus.Failed,
            },
            RequestMatches: existing.RequestHash.Span.SequenceEqual(fingerprint),
            IsExpired: existing.ExpiresAt <= now,
            LeaseIsLive: existing.LeaseUntil is { } until && until > now);
        var view = membership is null
            ? null
            : new ReservedWorkspaceMembership(
                membership.Role == WorkspaceWireValues.Owner,
                membership.MembershipStatus == WorkspaceWireValues.Active,
                membership.WorkspaceStatus == WorkspaceWireValues.Active);

        switch (ReservationResolution.Decide(snapshot, view))
        {
            case ReservationDecision.Replay:
                return TransactionOutcome.Rollback(new PhaseA(Verdict.Replay, existing.Id, existing.CreatedWorkspaceId));
            case ReservationDecision.RepairAndReplay:
                await reservations.CompleteAsync(existing.Id, userId, leaseToken: null, completedAt: now, ct).ConfigureAwait(false);
                return TransactionOutcome.Commit(new PhaseA(Verdict.Replay, existing.Id, existing.CreatedWorkspaceId));
            case ReservationDecision.TakeOver:
                var token = Guid.NewGuid();
                return await reservations.TakeOverAsync(existing.Id, userId, token, now + settings.LeaseDuration, ct).ConfigureAwait(false)
                    ? TransactionOutcome.Commit(new PhaseA(Verdict.Create, existing.Id, existing.CreatedWorkspaceId, token))
                    : TransactionOutcome.Rollback(new PhaseA(Verdict.InProgress));
            case ReservationDecision.InProgress:
                return TransactionOutcome.Rollback(new PhaseA(Verdict.InProgress));
            case ReservationDecision.Conflict:
                return TransactionOutcome.Rollback(new PhaseA(Verdict.Conflict));
            default:
                return TransactionOutcome.Rollback(new PhaseA(Verdict.NotFound));
        }
    }
}
