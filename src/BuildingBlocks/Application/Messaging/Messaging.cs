using DocRelay.BuildingBlocks.Application.Results;

namespace DocRelay.BuildingBlocks.Application.Messaging;

/// <summary>
/// Minimal, reference-only metadata of an integration event (SAD §09 envelope). The payload is the module's
/// plain Contracts record; it must carry no raw document text, token, email or other PII (receivers fetch
/// what they need under their own scope).
/// </summary>
public sealed record IntegrationEventMetadata(Guid AggregateId, long AggregateVersion, Guid CorrelationId, Guid? CausationId = null);

/// <summary>
/// Transactional outbox (F04-T01). Writes the event, its publish job and the dispatch pointer in the
/// <b>current tenant unit of work</b>, so they commit or roll back with the business change. Calling it
/// without an active unit of work fails closed.
/// </summary>
public interface IOutbox
{
    Task<Guid> EnqueueAsync<TEvent>(TEvent payload, IntegrationEventMetadata metadata, CancellationToken cancellationToken)
        where TEvent : class;
}

/// <summary>Delivery context handed to a consumer: the event identity and its envelope, never transport details.</summary>
public sealed record IntegrationEventContext(
    Guid EventId, string EventType, int SchemaVersion, Guid WorkspaceId, IntegrationEventMetadata Metadata, DateTimeOffset OccurredAtUtc);

/// <summary>
/// An in-process consumer (DB-only). Runs inside the delivery job's <c>CompleteJob</c> unit of work together with
/// its inbox row, so a duplicate delivery produces no second business effect. It must not call external providers;
/// schedule a job through <see cref="IOutbox"/> instead. A failure result or exception rolls back the delivery.
/// </summary>
public interface IIntegrationEventHandler<in TEvent>
    where TEvent : class
{
    Task<Result<bool>> HandleAsync(IntegrationEventContext context, TEvent payload, CancellationToken cancellationToken);
}
