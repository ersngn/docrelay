using System.Security.Cryptography;
using DocRelay.Workspaces.Application;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Workspaces.Infrastructure.Bootstrap;

/// <summary>
/// <see cref="ICreationReservationStore"/> for <c>docrelay_control</c> (ADR-015 §3/§5, Amendment A9 R1). Raw SQL is used only
/// for the advisory lock, the row lock and <c>ON CONFLICT DO NOTHING</c> (RAW_SQL_INVENTORY RS-33–RS-36); every statement is
/// parameterized. Updates are EF <c>ExecuteUpdate</c> (no RETURNING) within the control role's column grant.
/// </summary>
internal sealed class CreationReservationStore(WorkspaceControlDbContext db) : ICreationReservationStore
{
    /// <summary>First key of the two-key advisory lock: the W01 bootstrap namespace ("W01B").</summary>
    public const int LockNamespace = 0x57303142;

    public async Task LockUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var key = UserLockKey(userId);
        // RS-33: transaction-scoped, released at commit or rollback; pooled connections keep no lock.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockNamespace}, {key})", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReservationRecord?> FindForUpdateAsync(Guid userId, string idempotencyKey, CancellationToken cancellationToken)
    {
        // RS-34: row lock on the caller's reservation; the policy admits only the transaction user's rows.
        var rows = await db.Database.SqlQuery<LockedReservation>($"""
                SELECT id AS "Id", created_workspace_id AS "CreatedWorkspaceId", request_hash AS "RequestHash", status AS "Status",
                       lease_until AS "LeaseUntil", expires_at AS "ExpiresAt"
                FROM workspace.creation_requests
                WHERE user_id = {userId} AND idempotency_key = {idempotencyKey}
                FOR UPDATE
                """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count switch
        {
            0 => null,
            1 => new ReservationRecord(rows[0].Id, rows[0].CreatedWorkspaceId, rows[0].RequestHash, rows[0].Status, rows[0].LeaseUntil, rows[0].ExpiresAt),
            _ => throw new InvalidOperationException("The reservation key is not unique."),
        };
    }

    // RS-35: the database clock, read after the locks.
    public async Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken).ConfigureAwait(false);

    public async Task<(int Count, DateTimeOffset? Oldest)> CountCreatedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var recent = db.CreationRequests.AsNoTracking().Where(r => r.UserId == userId && r.CreatedAt > since);
        var count = await recent.CountAsync(cancellationToken).ConfigureAwait(false);
        var oldest = count == 0 ? null : await recent.MinAsync(static r => (DateTimeOffset?)r.CreatedAt, cancellationToken).ConfigureAwait(false);
        return (count, oldest);
    }

    public async Task<bool> TryInsertAsync(NewReservation reservation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        // RS-36: a duplicate (user, key) inserts nothing and leaves the transaction usable; any other conflict
        // (for example a duplicate reserved workspace id) still raises.
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO workspace.creation_requests
                (id, user_id, idempotency_key, request_hash, created_workspace_id, status, lease_token, lease_until, expires_at)
            VALUES ({reservation.Id}, {reservation.UserId}, {reservation.IdempotencyKey}, {reservation.RequestHash},
                    {reservation.CreatedWorkspaceId}, 'pending', {reservation.LeaseToken}, {reservation.LeaseUntil}, {reservation.ExpiresAt})
            ON CONFLICT (user_id, idempotency_key) DO NOTHING
            """, cancellationToken).ConfigureAwait(false);
        return inserted == 1;
    }

    public async Task<bool> TakeOverAsync(Guid reservationId, Guid userId, Guid leaseToken, DateTimeOffset leaseUntil, CancellationToken cancellationToken) =>
        await db.CreationRequests
            .Where(r => r.Id == reservationId && r.UserId == userId && r.Status == "pending")
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.LeaseToken, leaseToken).SetProperty(r => r.LeaseUntil, leaseUntil), cancellationToken)
            .ConfigureAwait(false) == 1;

    public async Task<bool> CompleteAsync(Guid reservationId, Guid userId, Guid? leaseToken, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        var pending = db.CreationRequests.Where(r => r.Id == reservationId && r.UserId == userId && r.Status == "pending");
        if (leaseToken is { } token)
        {
            pending = pending.Where(r => r.LeaseToken == token);
        }

        return await pending.ExecuteUpdateAsync(set => set
                .SetProperty(r => r.Status, "completed")
                .SetProperty(r => r.StatusCode, (short?)201)
                .SetProperty(r => r.CompletedAt, completedAt)
                .SetProperty(r => r.LeaseToken, (Guid?)null)
                .SetProperty(r => r.LeaseUntil, (DateTimeOffset?)null), cancellationToken)
            .ConfigureAwait(false) == 1;
    }

    /// <summary>Second key: the first four bytes of SHA-256 over the user id, so the lock key is deterministic per user.</summary>
    internal static int UserLockKey(Guid userId)
    {
        Span<byte> id = stackalloc byte[16];
        userId.TryWriteBytes(id, bigEndian: true, out _);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(id, hash);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(hash);
    }

    private sealed record LockedReservation(Guid Id, Guid CreatedWorkspaceId, byte[] RequestHash, string Status, DateTimeOffset? LeaseUntil, DateTimeOffset ExpiresAt);
}
