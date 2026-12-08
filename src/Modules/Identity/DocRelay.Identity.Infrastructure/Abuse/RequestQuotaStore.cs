using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Identity.Infrastructure.Abuse;

/// <summary>
/// The PostgreSQL quota store (ADR-015 Amendment A6; raw-SQL inventory RS-26 and RS-27: EF Core has neither an upsert
/// nor <c>SKIP LOCKED</c>). Two statements in the caller's control-plane transaction, in this order:
/// <list type="number">
/// <item><b>Consume</b> (RS-26): <c>INSERT … ON CONFLICT DO UPDATE</c> takes the partition's row lock, so concurrent
/// requests of one partition serialize on any replica and a concurrent first insert is resolved by the primary key. A
/// window that has ended (by <c>statement_timestamp()</c>, the database clock) restarts at 1; otherwise the count rises
/// and saturates at limit + 1, so requests past the limit never extend the window.</item>
/// <item><b>Purge</b> (RS-27): at most 8 expired rows of <i>other</i> partitions, oldest first. It never waits
/// (<c>SKIP LOCKED</c>) and never touches the caller's row, so the two statements cannot form a lock cycle.</item>
/// </list>
/// Under traffic expired rows cannot accumulate; without later quota requests they stay (owner decision D3: physical
/// retention is not bounded by the window).
/// </summary>
internal sealed class RequestQuotaStore(IdentityModuleDbContext db, QuotaPartitionKey partitionKey) : IRequestQuotaStore
{
    public const int PurgeBatch = 8;

    public async Task<QuotaConsumption> ConsumeAsync(
        RequestQuotaOperation operation, string clientPartition, int permitLimit, TimeSpan window, CancellationToken cancellationToken)
    {
        var name = QuotaPartitionKey.StorageName(operation);
        var hash = partitionKey.Hash(operation, clientPartition);
        var saturation = permitLimit + 1;

        var consumed = await db.Database.SqlQuery<ConsumedRow>($"""
            INSERT INTO identity.request_quotas AS q (operation, partition_hash, window_ends_at, permits_used)
            VALUES ({name}, {hash}, statement_timestamp() + {window}, 1)
            ON CONFLICT (operation, partition_hash) DO UPDATE SET
              window_ends_at = CASE WHEN q.window_ends_at <= statement_timestamp() THEN EXCLUDED.window_ends_at ELSE q.window_ends_at END,
              permits_used = CASE WHEN q.window_ends_at <= statement_timestamp() THEN 1 ELSE LEAST(q.permits_used + 1, {saturation}) END
            RETURNING q.permits_used AS "PermitsUsed", q.window_ends_at AS "WindowEndsAt", statement_timestamp() AS "Now"
            """).ToListAsync(cancellationToken).ConfigureAwait(false);

        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM identity.request_quotas
            WHERE (operation, partition_hash) IN (
              SELECT operation, partition_hash FROM identity.request_quotas
              WHERE window_ends_at <= statement_timestamp() AND NOT (operation = {name} AND partition_hash = {hash})
              ORDER BY window_ends_at LIMIT {PurgeBatch} FOR UPDATE SKIP LOCKED)
            """, cancellationToken).ConfigureAwait(false);

        var row = consumed.Single();
        return new QuotaConsumption(row.PermitsUsed, row.WindowEndsAt, row.Now);
    }

    private sealed record ConsumedRow(int PermitsUsed, DateTimeOffset WindowEndsAt, DateTimeOffset Now);
}
