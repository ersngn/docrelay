using DocRelay.BuildingBlocks.Application.Idempotency;

namespace DocRelay.IntegrationTests.Idempotency;

/// <summary>
/// TEST DOUBLE ONLY (owner decision 3, ADR-014). Not durable, not shared across processes, never
/// registered in production. It defines the expected semantics that the future PostgreSQL store must
/// reproduce, proven by <see cref="IdempotencyStoreContractTests"/>.
/// </summary>
public sealed class InMemoryIdempotencyStore(TimeProvider clock) : IIdempotencyStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<IdempotencyScope, Entry> _entries = [];

    public Task<IdempotencyReservation> ReserveAsync(IdempotencyScope scope, ReadOnlyMemory<byte> fingerprint, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(scope, out var existing) && existing.ExpiresAt > clock.GetUtcNow())
            {
                if (!existing.Fingerprint.AsSpan().SequenceEqual(fingerprint.Span))
                {
                    return Task.FromResult(new IdempotencyReservation(IdempotencyReservationStatus.Conflict));
                }

                return Task.FromResult(existing.Receipt is null
                    ? new IdempotencyReservation(IdempotencyReservationStatus.InProgress)
                    : new IdempotencyReservation(IdempotencyReservationStatus.Replay, existing.ReservationId, existing.Receipt));
            }

            var entry = new Entry(Guid.CreateVersion7(), fingerprint.ToArray(), expiresAt, null);
            _entries[scope] = entry;
            return Task.FromResult(new IdempotencyReservation(IdempotencyReservationStatus.Reserved, entry.ReservationId));
        }
    }

    public Task CompleteAsync(IdempotencyScope scope, Guid reservationId, IdempotencyReceipt receipt, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(scope, out var entry) || entry.ReservationId != reservationId || entry.Receipt is not null)
            {
                throw new InvalidOperationException("The reservation is not owned by this caller.");
            }

            _entries[scope] = entry with { Receipt = receipt };
        }

        return Task.CompletedTask;
    }

    public Task AbandonAsync(IdempotencyScope scope, Guid reservationId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(scope, out var entry) && entry.ReservationId == reservationId && entry.Receipt is null)
            {
                _entries.Remove(scope);
            }
        }

        return Task.CompletedTask;
    }

    private sealed record Entry(Guid ReservationId, byte[] Fingerprint, DateTimeOffset ExpiresAt, IdempotencyReceipt? Receipt);
}

/// <summary>A controllable clock for expiry tests.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
