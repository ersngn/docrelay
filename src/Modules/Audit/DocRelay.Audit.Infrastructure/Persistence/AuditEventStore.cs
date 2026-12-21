using DocRelay.Audit.Application;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.Audit.Infrastructure.Persistence;

/// <summary>
/// The only writer of <c>audit.audit_events</c> (U01 design §5.3). It joins the caller's tenant unit of work (the delivery's
/// <c>CompleteJob</c> transaction) and fails closed without one or without an entered scope, so the row commits or rolls back with
/// the inbox row. One reviewed statement (RS-59): <c>INSERT … ON CONFLICT (workspace_id, source_event_id) DO NOTHING</c>; the
/// <c>workspace_id</c> is the entered scope's, never the payload's (RLS <c>WITH CHECK</c> enforces it too); <c>created_at</c>
/// is the database default (no column grant).
/// </summary>
internal sealed class AuditEventStore(AuditDbContext db, ITenantUnitOfWork unitOfWork, IWorkspaceScope scope) : IAuditEventStore
{
    public async Task<bool> AppendAsync(AuditEventRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!unitOfWork.IsActive || scope.WorkspaceId is not { } workspaceId)
        {
            throw new InvalidOperationException("Audit rows are appended only inside the delivery's tenant unit of work.");
        }

        var id = Guid.CreateVersion7();
        return await db.ExecuteInTenantTransactionAsync(async ct =>
        {
            var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO audit.audit_events
                (id, workspace_id, source_event_id, actor_type, actor_id, action_code, resource_type, resource_id, outcome, reason_code,
                 correlation_id, occurred_at)
            VALUES ({id}, {workspaceId}, {record.SourceEventId}, {record.ActorType}, {record.ActorId}, {record.Action}, {record.ResourceType},
                    {record.ResourceId}, {record.Outcome}, {record.ReasonCode}, {record.CorrelationId}, {record.OccurredAt})
            ON CONFLICT (workspace_id, source_event_id) DO NOTHING
            """, ct).ConfigureAwait(false);
            if (inserted == 1)
            {
                return true;
            }

            // The source event already has a row (a redelivery). It must be this event's row: a different row under the same
            // source id (written by anything else) is refused, so the delivery dead-letters instead of acknowledging it.
            var existing = await db.Events.AsNoTracking().SingleAsync(e => e.SourceEventId == record.SourceEventId, ct).ConfigureAwait(false);
            return existing.ActorType == record.ActorType && existing.ActorId == record.ActorId && existing.ActionCode == record.Action
                && existing.ResourceType == record.ResourceType && existing.ResourceId == record.ResourceId && existing.Outcome == record.Outcome
                && existing.ReasonCode == record.ReasonCode && existing.CorrelationId == record.CorrelationId
                && existing.OccurredAt == Microseconds(record.OccurredAt);
        }, cancellationToken).ConfigureAwait(false);
    }

    // PostgreSQL keeps microseconds; Npgsql truncates the extra ticks when it writes.
    private static DateTimeOffset Microseconds(DateTimeOffset value) => value.AddTicks(-(value.Ticks % 10)).ToUniversalTime();
}
