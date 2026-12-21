using DocRelay.Audit.Contracts;
using DocRelay.Audit.Domain;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.Audit.Application;

/// <summary>One audit row to append (identifiers and allow-listed codes only).</summary>
public sealed record AuditEventRecord(
    Guid SourceEventId, string ActorType, Guid ActorId, string Action, string ResourceType, Guid ResourceId, string Outcome, string? ReasonCode,
    Guid CorrelationId, DateTimeOffset OccurredAt);

/// <summary>
/// Audit-owned writes inside the caller's tenant unit of work (the delivery's <c>CompleteJob</c> transaction). The store fails
/// closed without an active unit of work or an entered scope, and appends with <c>ON CONFLICT (workspace_id, source_event_id) DO
/// NOTHING</c>, so a source event yields at most one row.
/// </summary>
public interface IAuditEventStore
{
    /// <summary>
    /// True when the row was appended, or when the source event already has exactly this row (a redelivery); false when a
    /// different row holds the source event (refused: never acknowledged).
    /// </summary>
    Task<bool> AppendAsync(AuditEventRecord record, CancellationToken cancellationToken);
}

/// <summary>
/// The <c>audit.recorder</c> consumer of <see cref="AuditRequested"/> (U01 design §5.3). The F04 runtime stores the inbox row and
/// this effect in one tenant transaction scoped to the verified delivery workspace; a refusal (an error result) or an exception
/// rolls both back, so the delivery retries and then dead-letters with nothing written. The durable effect happens at most once
/// per source event (inbox plus the unique source key); invocation is at-least-once (ADR-016 §8).
/// <para>Validation, in order (design §5.2; rules 1–2 also run in the registry: a payload unreadable as v1 never gets here):
/// 1 schema version 1; 2 a payload; 3 the payload names the delivery workspace; 4 an actor; 5 an allow-listed (action, resource
/// type) pair; 6 a resource id; 7 an occurrence time; 8 the outcome (null only for legacy codes, else allowed); 9 the reason
/// code (null for success, else allowed). The correlation id is the trusted envelope's, never the payload's.</para>
/// </summary>
public sealed class AuditRecorder(IAuditEventStore store, AuditCatalog catalog) : IIntegrationEventHandler<AuditRequested>
{
    public const string Consumer = "audit.recorder";

    public async Task<Result<bool>> HandleAsync(IntegrationEventContext context, AuditRequested payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Validate(context, payload, catalog, out var outcome) != AuditRejection.None || payload is null)
        {
            return new Error(ErrorCodes.DomainValidationFailed);
        }

        var consistent = await store.AppendAsync(new AuditEventRecord(
            context.EventId, AuditActorTypes.User, payload.ActorUserId, payload.Action, payload.ResourceType, payload.ResourceId, outcome,
            payload.ReasonCode, context.Metadata.CorrelationId, payload.OccurredAt), cancellationToken).ConfigureAwait(false);
        return consistent ? true : new Error(ErrorCodes.DomainValidationFailed); // a different row holds this source event
    }

    /// <summary>Rules 1–9 (design §5.2); <see cref="AuditRejection.None"/> when the event may be recorded.</summary>
    public static AuditRejection Validate(IntegrationEventContext context, AuditRequested? payload, AuditCatalog catalog, out string outcome)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(catalog);
        outcome = AuditOutcomes.Success;
        if (context.SchemaVersion != AuditRequested.SchemaVersion)
        {
            return AuditRejection.UnsupportedVersion;
        }

        if (payload is null)
        {
            return AuditRejection.MissingPayload;
        }

        if (payload.WorkspaceId == Guid.Empty || context.WorkspaceId == Guid.Empty || payload.WorkspaceId != context.WorkspaceId)
        {
            return AuditRejection.TenantMismatch;
        }

        if (payload.ActorUserId == Guid.Empty)
        {
            return AuditRejection.MissingActor;
        }

        if (payload.Action is null || payload.ResourceType is null || !catalog.TryGet(payload.Action, out var rule)
            || !string.Equals(rule.ResourceType, payload.ResourceType, StringComparison.Ordinal))
        {
            return AuditRejection.UnknownAction;
        }

        if (payload.ResourceId == Guid.Empty)
        {
            return AuditRejection.MissingResource;
        }

        if (payload.OccurredAt == default)
        {
            return AuditRejection.MissingOccurredAt;
        }

        return catalog.Check(payload.Action, payload.ResourceType, payload.Outcome, payload.ReasonCode, out outcome);
    }
}
