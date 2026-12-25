using System.Collections.Immutable;
using DocRelay.Audit.Contracts;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Audit.Infrastructure.Persistence;

/// <summary>
/// The <see cref="IActivityQuery"/> port (U01 design §5.5): reads the entered scope's rows in a tenant read transaction (RLS needs
/// the scope inside a transaction) through the EF query filter and the canonical policy. Keyset on (<c>occurred_at</c> DESC,
/// <c>id</c> DESC); filters are exact; the range is half-open. Kept apart from the recorder's store (ADR-019 §2.5.4 positive
/// control for ADR019-T01).
/// </summary>
internal sealed class ActivityQuery(AuditDbContext db) : IActivityQuery
{
    public async Task<ImmutableArray<ActivityRow>> ListAsync(ActivityFilter filter, ActivityPosition? after, int take, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var query = db.Events.AsNoTracking();
        if (filter.ResourceId is { } resourceId)
        {
            query = query.Where(e => e.ResourceId == resourceId);
        }

        if (filter.Action is { } action)
        {
            query = query.Where(e => e.ActionCode == action);
        }

        if (filter.From is { } from)
        {
            query = query.Where(e => e.OccurredAt >= from);
        }

        if (filter.To is { } to)
        {
            query = query.Where(e => e.OccurredAt < to);
        }

        if (after is { } position)
        {
            var (occurredAt, id) = (position.OccurredAt, position.Id);
            query = query.Where(e => e.OccurredAt < occurredAt || (e.OccurredAt == occurredAt && e.Id < id));
        }

        var rows = await db.ExecuteInTenantTransactionAsync(ct => query
            .OrderByDescending(static e => e.OccurredAt).ThenByDescending(static e => e.Id)
            .Take(take)
            .Select(static e => new ActivityRow(e.Id, e.ActorType, e.ActorId, e.ActionCode, e.ResourceType, e.ResourceId, e.OccurredAt,
                e.Outcome, e.ReasonCode, e.CorrelationId))
            .ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return [.. rows];
    }
}
