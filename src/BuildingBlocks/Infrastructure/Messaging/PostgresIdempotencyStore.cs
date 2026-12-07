using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging;

public sealed class DurableIdempotencyOptions
{
    /// <summary>Bound on waiting for a concurrent same-key owner (ADR-014 A3); a timeout becomes 409 in progress.</summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Durable idempotency on <c>messaging.idempotency_requests</c> (F04-T04, ADR-014 F04 amendment A3). Every call
/// runs in the <b>current tenant unit of work</b>, so the reservation, the business effect and the receipt
/// commit or roll back together. Concurrency is enforced by the unique key, not an application lock: a
/// same-key request blocks on the uncommitted owner and then sees Replay / Conflict, or reserves after a rollback.
/// </summary>
public sealed class PostgresIdempotencyStore(MessagingDbContext messaging, TenantUnitOfWork unitOfWork, DurableIdempotencyOptions options)
    : IIdempotencyStore
{
    private const string LockNotAvailable = "55P03";

    public async Task<IdempotencyReservation> ReserveAsync(IdempotencyScope scope, ReadOnlyMemory<byte> fingerprint, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!unitOfWork.IsActive)
        {
            return new IdempotencyReservation(IdempotencyReservationStatus.Unavailable);
        }

        var actor = Convert.FromHexString(scope.ActorScope);
        var hash = fingerprint.ToArray();
        var candidateId = Guid.CreateVersion7();
        var lockTimeoutMs = checked((int)Math.Clamp(options.LockTimeout.TotalMilliseconds, 1, 60_000));

        try
        {
            return await messaging.ExecuteInTenantTransactionAsync(async ct =>
            {
#pragma warning disable EF1002 // integer from validated options; SET LOCAL cannot take a bind parameter
                await messaging.Database.ExecuteSqlRawAsync($"SET LOCAL lock_timeout = {lockTimeoutMs}", ct).ConfigureAwait(false);
#pragma warning restore EF1002
                var reserved = await messaging.Database.SqlQuery<Guid>($"""
                    INSERT INTO messaging.idempotency_requests
                      (id, workspace_id, actor_scope_hash, operation, idempotency_key, request_hash, expires_at)
                    VALUES ({candidateId}, {scope.WorkspaceId}, {actor}, {scope.Operation}, {scope.Key}, {hash}, {expiresAt})
                    ON CONFLICT (workspace_id, actor_scope_hash, operation, idempotency_key)
                    DO UPDATE SET request_hash = EXCLUDED.request_hash, resource_id = NULL, status_code = NULL,
                                  expires_at = EXCLUDED.expires_at, created_at = now()
                    WHERE messaging.idempotency_requests.expires_at <= now()
                    RETURNING id AS "Value"
                    """).ToListAsync(ct).ConfigureAwait(false);
                // The bound applies only to the reservation wait, never to the handler's own locks (M3).
                await messaging.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = DEFAULT", ct).ConfigureAwait(false);
                if (reserved.Count == 1)
                {
                    return new IdempotencyReservation(IdempotencyReservationStatus.Reserved, reserved[0]);
                }

                var existing = await messaging.IdempotencyRequests.AsNoTracking()
                    .Where(r => r.WorkspaceId == scope.WorkspaceId && r.ActorScopeHash == actor && r.Operation == scope.Operation && r.IdempotencyKey == scope.Key)
                    .Select(r => new { r.Id, r.RequestHash, r.ResourceId, r.StatusCode })
                    .SingleAsync(ct).ConfigureAwait(false);

                if (!existing.RequestHash.AsSpan().SequenceEqual(hash))
                {
                    return new IdempotencyReservation(IdempotencyReservationStatus.Conflict);
                }

                // A committed live row always carries its receipt (written in the owner's transaction).
                return existing.StatusCode is { } status
                    ? new IdempotencyReservation(IdempotencyReservationStatus.Replay, existing.Id, new IdempotencyReceipt(existing.ResourceId, status))
                    : new IdempotencyReservation(IdempotencyReservationStatus.InProgress);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsLockTimeout(error))
        {
            // The waiter's transaction is aborted; the pipeline rolls the whole unit of work back. EF Core wraps
            // the PostgresException ("likely transient"), so the whole exception chain is inspected.
            return new IdempotencyReservation(IdempotencyReservationStatus.InProgress);
        }
    }

    private static bool IsLockTimeout(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: LockNotAvailable })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Writes the receipt in the same transaction. A failure throws and rolls back the business effect.</summary>
    public async Task CompleteAsync(IdempotencyScope scope, Guid reservationId, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!unitOfWork.IsActive)
        {
            throw new InvalidOperationException("Idempotency receipts are written only inside the tenant unit of work.");
        }

        // NEVER MERGE: planted defects.
        var updated = Mutation.Is("receipt-status-not-written")
            ? await messaging.ExecuteInTenantTransactionAsync(ct => messaging.IdempotencyRequests.Where(request => request.Id == reservationId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(request => request.ResourceId, receipt.ResourceId), ct), cancellationToken).ConfigureAwait(false)
            : Mutation.Is("receipt-ungranted-column")
                ? await messaging.ExecuteInTenantTransactionAsync(ct => messaging.IdempotencyRequests.Where(request => request.Id == reservationId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(request => request.ResourceId, receipt.ResourceId)
                        .SetProperty(request => request.StatusCode, receipt.StatusCode).SetProperty(request => request.Operation, "planted"), ct), cancellationToken).ConfigureAwait(false)
                : await messaging.ExecuteInTenantTransactionAsync(ct => messaging.IdempotencyRequests
            .Where(request => request.Id == reservationId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(request => request.ResourceId, receipt.ResourceId)
                .SetProperty(request => request.StatusCode, receipt.StatusCode), ct), cancellationToken).ConfigureAwait(false);
        if (updated != 1)
        {
            throw new InvalidOperationException("The idempotency reservation was not found in this transaction.");
        }
    }

    /// <summary>No-op: abandoning is a rollback of the unit of work, which removes the reservation.</summary>
    public Task AbandonAsync(IdempotencyScope scope, Guid reservationId, CancellationToken cancellationToken) => Task.CompletedTask;
}
