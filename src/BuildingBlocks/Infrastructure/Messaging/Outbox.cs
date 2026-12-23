using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.BuildingBlocks.Infrastructure.Messaging;

/// <summary>Built-in DB-only job types of the messaging runtime.</summary>
public static class MessagingJobTypes
{
    /// <summary>Fans an outbox event out to one delivery job per registered consumer, then marks it published.</summary>
    public const string OutboxPublish = "outbox.publish";

    /// <summary>Delivers one event to one consumer: inbox row + consumer effect in the same transaction.</summary>
    public const string EventDeliver = "event.deliver";
}

internal sealed record EventRegistration(Type EventType, string Name, int SchemaVersion);

internal sealed record ConsumerRegistration(
    string EventName, string Consumer, Type HandlerType,
    Func<IServiceProvider, IntegrationEventContext, string, CancellationToken, Task<Result<bool>>> Invoke);

/// <summary>Explicit event/consumer registry built from module registrations (no scanning).</summary>
public sealed class IntegrationEventRegistry
{
    private readonly Dictionary<Type, EventRegistration> _byType;
    private readonly Dictionary<string, List<ConsumerRegistration>> _consumers;

    internal IntegrationEventRegistry(IEnumerable<EventRegistration> events, IEnumerable<ConsumerRegistration> consumers)
    {
        _byType = events.ToDictionary(e => e.EventType);
        if (_byType.Values.GroupBy(e => e.Name, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            throw new InvalidOperationException("Integration event names must be unique.");
        }

        _consumers = consumers.GroupBy(c => c.EventName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var group in _consumers.Values)
        {
            if (group.GroupBy(c => c.Consumer, StringComparer.Ordinal).Any(g => g.Count() > 1))
            {
                throw new InvalidOperationException("A consumer name may subscribe to an event only once.");
            }
        }
    }

    internal EventRegistration For(Type eventType) =>
        _byType.TryGetValue(eventType, out var registration)
            ? registration
            : throw new InvalidOperationException($"Integration event {eventType.Name} is not registered.");

    internal IReadOnlyList<ConsumerRegistration> ConsumersOf(string eventName) =>
        _consumers.TryGetValue(eventName, out var list) ? list : [];

    internal ConsumerRegistration? Consumer(string eventName, string consumer) =>
        ConsumersOf(eventName).FirstOrDefault(c => string.Equals(c.Consumer, consumer, StringComparison.Ordinal));
}

public static class IntegrationEventServiceCollectionExtensions
{
    internal static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    /// <summary>Registers an event contract (a module Contracts record) under a stable name.</summary>
    public static IServiceCollection AddIntegrationEvent<TEvent>(this IServiceCollection services, string name, int schemaVersion = 1)
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        services.AddSingleton(new EventRegistration(typeof(TEvent), name, schemaVersion));
        return services;
    }

    /// <summary>Registers an in-process, DB-only consumer of <typeparamref name="TEvent"/>.</summary>
    public static IServiceCollection AddIntegrationEventHandler<TEvent, THandler>(this IServiceCollection services, string eventName, string consumer)
        where TEvent : class
        where THandler : class, IIntegrationEventHandler<TEvent>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        if (consumer.Length > 100)
        {
            throw new ArgumentException("Consumer names are at most 100 characters.", nameof(consumer));
        }

        services.AddScoped<THandler>();
        services.AddSingleton(new ConsumerRegistration(eventName, consumer, typeof(THandler), static async (sp, context, json, ct) =>
        {
            TEvent? payload;
            try
            {
                payload = JsonSerializer.Deserialize<TEvent>(json, PayloadJson);
            }
            catch (JsonException)
            {
                payload = null;
            }

            return payload is null
                ? new Error(ErrorCodes.DomainValidationFailed)
                : await sp.GetRequiredService<THandler>().HandleAsync(context, payload, ct).ConfigureAwait(false);
        }));
        return services;
    }
}

/// <summary>
/// The transactional outbox (ADR-016, F04-T01). Writes the event, its <see cref="MessagingJobTypes.OutboxPublish"/>
/// job and the dispatch pointer through the <b>enlisted</b> messaging context, in the current tenant unit of work.
/// </summary>
public sealed class Outbox(
    MessagingDbContext messaging, TenantUnitOfWork unitOfWork, IWorkspaceScope workspaceScope,
    IntegrationEventRegistry registry, JobRuntimeOptions options, TimeProvider clock) : IOutbox
{
    public async Task<Guid> EnqueueAsync<TEvent>(TEvent payload, IntegrationEventMetadata metadata, CancellationToken cancellationToken)
        where TEvent : class
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(metadata);
        if (!unitOfWork.IsActive)
        {
            throw new InvalidOperationException("The outbox writes only inside the tenant unit of work of the business change.");
        }

        var workspaceId = workspaceScope.WorkspaceId ?? throw new InvalidOperationException("No workspace scope.");
        var registration = registry.For(typeof(TEvent));
        var now = clock.GetUtcNow();
        var outboxId = Guid.CreateVersion7(now);
        var jobId = Guid.CreateVersion7(now);

        await messaging.ExecuteInTenantTransactionAsync(async ct =>
        {
            messaging.Outbox.Add(new OutboxMessageRow
            {
                Id = outboxId,
                WorkspaceId = workspaceId,
                EventType = registration.Name,
                SchemaVersion = checked((short)registration.SchemaVersion),
                AggregateId = metadata.AggregateId,
                AggregateVersion = metadata.AggregateVersion,
                CorrelationId = metadata.CorrelationId,
                Payload = JsonSerializer.Serialize(payload, IntegrationEventServiceCollectionExtensions.PayloadJson),
                Status = "pending",
                AvailableAt = now,
                CreatedAt = now,
            });
            messaging.Jobs.Add(NewJob(jobId, workspaceId, MessagingJobTypes.OutboxPublish, outboxId, $"outbox:{outboxId:N}", "{}", now));
            await messaging.SaveChangesAsync(ct).ConfigureAwait(false);
            await EnqueuePointerAsync(messaging, workspaceId, jobId, options.MaxAttempts, now, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return outboxId;
    }

    internal static JobRow NewJob(Guid id, Guid workspaceId, string type, Guid resourceId, string key, string payload, DateTimeOffset now) => new()
    {
        Id = id,
        WorkspaceId = workspaceId,
        JobType = type,
        ResourceId = resourceId,
        IdempotencyKey = key,
        Payload = payload,
        Status = "queued",
        AttemptFence = 0,
        Version = 1,
        CreatedAt = now,
    };

    /// <summary>Runtime-role pointer insert, allowed by <c>dispatch_enqueue</c> only for the scoped workspace. The messaging runtime's own
    /// jobs use the default lane; a module job uses its declared one (<see cref="JobScheduler"/>).</summary>
    internal static async Task EnqueuePointerAsync(MessagingDbContext messaging, Guid workspaceId, Guid jobId, int maxAttempts, DateTimeOffset availableAt,
        CancellationToken cancellationToken, JobLane lane = JobLane.Default)
    {
        var pointerId = Guid.CreateVersion7();
        var laneName = JobLanes.ToWire(lane);
        await messaging.Database.ExecuteSqlAsync($"""
            INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, available_at, max_attempts, lane)
            VALUES ({pointerId}, {workspaceId}, {jobId}, {availableAt}, {maxAttempts}, {laneName})
            """, cancellationToken).ConfigureAwait(false);
    }
}
