using System.Collections.Immutable;

namespace DocRelay.Audit.Contracts;

/// <summary>
/// The Audit read port (U01 design §5.5, OD-U01-8): the activity of the <b>entered</b> workspace scope, newest first. Implemented
/// by Audit.Infrastructure over its own table inside a tenant read transaction; consumed by the module that owns the authorization
/// of the resource (Workspaces for <c>listActivity</c>; Collections later). The caller must have authorized the actor and entered
/// the scope; the port adds no authorization of its own. Its own DTOs only (Contracts reference nothing).
/// </summary>
public interface IActivityQuery
{
    /// <summary>At most <paramref name="take"/> rows matching <paramref name="filter"/>, strictly after <paramref name="after"/>.</summary>
    Task<ImmutableArray<ActivityRow>> ListAsync(ActivityFilter filter, ActivityPosition? after, int take, CancellationToken cancellationToken);
}

/// <summary>Validated filters: exact resource id and action, and the half-open occurrence range [<see cref="From"/>, <see cref="To"/>).</summary>
public sealed record ActivityFilter(Guid? ResourceId, string? Action, DateTimeOffset? From, DateTimeOffset? To);

/// <summary>Keyset position: (<c>occurred_at</c> DESC, <c>id</c> DESC).</summary>
public readonly record struct ActivityPosition(DateTimeOffset OccurredAt, Guid Id);

/// <summary>One audit row as stored: identifiers and allow-listed codes only.</summary>
public sealed record ActivityRow(
    Guid Id, string ActorType, Guid? ActorId, string Action, string ResourceType, Guid? ResourceId, DateTimeOffset OccurredAt,
    string Outcome, string? ReasonCode, Guid CorrelationId);
