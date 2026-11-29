namespace DocRelay.BuildingBlocks.Application.Security;

/// <summary>Separate access surfaces with separate cookies and policies (API Specification §1).</summary>
public enum ActorAudience
{
    None = 0,
    Business,
    Recipient,
    Platform,

    /// <summary>
    /// Internal background worker (Database Design <c>actor_type = 'system'</c>, ADR-016 §5). Created only by
    /// the Worker host's trusted infrastructure, never from client input; the API host cannot produce it.
    /// </summary>
    System,
}

/// <summary>
/// The server-verified caller of the current unit of work. It is derived from the authenticated
/// session (I02/A02/ADM-04), never from request JSON, route values or headers. It identifies the caller
/// only; it does not grant access to any workspace (authorizers decide that, ADR-013 decision 3).
/// </summary>
public interface ICurrentActor
{
    bool IsAuthenticated { get; }

    ActorAudience Audience { get; }

    /// <summary>Stable subject id (user id, verified recipient grant lineage or platform admin); null when anonymous.</summary>
    string? SubjectId { get; }
}

/// <summary>For hosts without an HTTP caller (worker) and as the safe default: nobody.</summary>
public sealed class AnonymousActor : ICurrentActor
{
    public static AnonymousActor Instance { get; } = new();

    public bool IsAuthenticated => false;

    public ActorAudience Audience => ActorAudience.None;

    public string? SubjectId => null;
}
