namespace DocRelay.Audit.Contracts;

/// <summary>
/// Integration event <see cref="Name"/> v1: a module asks the Audit module (U01) to record an action. Producers write it
/// through their tenant outbox, atomically with the change (ADR-015 §6); the Audit module consumes it idempotently and writes
/// its own rows. Identifiers and stable codes only: no names, emails, tokens or request bodies.
/// <para>Before U01 there is no consumer: F04's publish step marks the outbox row <c>published</c> with zero deliveries.
/// U01 must backfill from those rows (ADR-015 Amendment A9, owner decision D-18).</para>
/// </summary>
public sealed record AuditRequested(
    string Action, Guid WorkspaceId, Guid ActorUserId, string ResourceType, Guid ResourceId, DateTimeOffset OccurredAt)
{
    public const string Name = "audit.audit_requested";

    public const int SchemaVersion = 1;

    /// <summary>W01's action code (ADR-015 §5 phase B).</summary>
    public const string WorkspaceCreatedAction = "workspace.created";
}
