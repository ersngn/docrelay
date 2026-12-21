using System.Text.Json.Serialization;

namespace DocRelay.Audit.Contracts;

/// <summary>
/// Integration event <see cref="Name"/> v1: a module asks the Audit module (U01) to record an action. Producers write it
/// through their tenant outbox, atomically with the change (ADR-015 §6); the Audit module consumes it idempotently and writes
/// its own rows. Identifiers and stable codes only: no names, emails, tokens or request bodies.
/// <para>U01 (design §5.2, OD-U01-13): <see cref="Outcome"/> and <see cref="ReasonCode"/> are optional additions to v1 (no v2).
/// They are omitted from the JSON when null, so a legacy emission keeps exactly its six v1 properties, and a retained v1 payload
/// reads them as null. A null outcome means <c>success</c> only for the legacy action codes. The correlation id is never part of
/// the payload: it is the envelope's (<c>IntegrationEventMetadata.CorrelationId</c>). Retained pre-U01 rows are recorded by the
/// consumer catch-up (ADR-015 A9.6, ADR-016 Amendment A1).</para>
/// </summary>
public sealed record AuditRequested(
    string Action, Guid WorkspaceId, Guid ActorUserId, string ResourceType, Guid ResourceId, DateTimeOffset OccurredAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasonCode = null)
{
    public const string Name = "audit.audit_requested";

    public const int SchemaVersion = 1;

    /// <summary>W01's action code (ADR-015 §5 phase B).</summary>
    public const string WorkspaceCreatedAction = "workspace.created";
}
