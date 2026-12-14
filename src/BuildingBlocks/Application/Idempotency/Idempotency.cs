using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;

namespace DocRelay.BuildingBlocks.Application.Idempotency;

/// <summary>
/// The client's key plus a digest of the canonical request (route resource, payload, original If-Match). Two modes:
/// <list type="bullet">
/// <item><b>Eager</b> (every command except those opted in by ADR-021): the 32-byte digest is given at construction and
/// is unchanged by ADR-021 (decision 8).</item>
/// <item><b>Deferred</b> (ADR-021, accepted 2026-12-14; <c>createTemplate</c> only): a write-once
/// <see cref="FingerprintSlot"/> filled by the command's validator. <see cref="Fingerprint"/> is not available in this
/// mode (it throws); <see cref="IdempotencyBehavior{TRequest,TResult}"/> copies the digest out with
/// <see cref="TryCopyFingerprint"/>, and an unfilled slot fails closed.</item>
/// </list>
/// <see cref="ToString"/> prints the operation only: neither the key nor any digest.
/// </summary>
public sealed record IdempotencyRequest
{
    public const int MinKeyLength = 16;
    public const int MaxKeyLength = 120;
    public const int MaxOperationLength = 100;

    public IdempotencyRequest(string operation, string key, ReadOnlyMemory<byte> fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (operation.Length > MaxOperationLength)
        {
            throw new ArgumentException("Operation name is too long.", nameof(operation));
        }

        if (!IsValidKey(key))
        {
            throw new ArgumentException("Idempotency key must be 16–120 visible ASCII characters.", nameof(key));
        }

        if (fingerprint.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("Fingerprint must be a SHA-256 digest.", nameof(fingerprint));
        }

        Operation = operation;
        Key = key;
        _fingerprint = fingerprint;
    }

    /// <summary>ADR-021 decision 1: the deferred path; the digest is written later into <paramref name="slot"/>.</summary>
    public IdempotencyRequest(string operation, string key, FingerprintSlot slot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (operation.Length > MaxOperationLength)
        {
            throw new ArgumentException("Operation name is too long.", nameof(operation));
        }

        if (!IsValidKey(key))
        {
            throw new ArgumentException("Idempotency key must be 16–120 visible ASCII characters.", nameof(key));
        }

        Operation = operation;
        Key = key;
        _slot = slot ?? throw new ArgumentNullException(nameof(slot));
    }

    private readonly ReadOnlyMemory<byte> _fingerprint;
    private readonly FingerprintSlot? _slot;

    public string Operation { get; }

    public string Key { get; }

    /// <summary>True for the ADR-021 deferred mode.</summary>
    public bool IsDeferred => _slot is not null;

    /// <summary>The eager digest. In the deferred mode there is none: reading it is a defect and throws (ADR-021 decision 1).</summary>
    public ReadOnlyMemory<byte> Fingerprint => _slot is null
        ? _fingerprint
        : throw new InvalidOperationException("A deferred idempotency request has no eager fingerprint; use TryCopyFingerprint.");

    /// <summary>
    /// A fresh copy of the 32-byte digest: the eager one, or the deferred slot's once filled. False only for an unfilled
    /// slot (fail closed, ADR-021 decision 7). Never returns memory over the slot's buffer.
    /// </summary>
    public bool TryCopyFingerprint(out byte[] digest)
    {
        if (_slot is null)
        {
            digest = _fingerprint.ToArray();
            return true;
        }

        var copy = new byte[FingerprintSlot.Length];
        if (_slot.TryCopyTo(copy))
        {
            digest = copy;
            return true;
        }

        digest = [];
        return false;
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(nameof(Operation)).Append(" = ").Append(Operation);
        return true;
    }

    /// <summary>OpenAPI: 16–120 characters. Restricted to visible ASCII so keys are safe to store and compare.</summary>
    public static bool IsValidKey(string? key) =>
        key is { Length: >= MinKeyLength and <= MaxKeyLength } && key.All(static c => c is > ' ' and <= '~');
}

/// <summary>A command whose effect must happen at most once per key (API guide §3).</summary>
public interface IIdempotentCommand
{
    IdempotencyRequest Idempotency { get; }
}

/// <summary>
/// Implemented by the handler of an <see cref="IIdempotentCommand"/>. A replay returns the
/// <b>current</b> state of the receipt's resource (the original ETag may have advanced) after the caller
/// was re-authorized; nothing sensitive is cached.
/// </summary>
public interface IIdempotentHandler<in TCommand, TResult>
{
    IdempotencyReceipt CreateReceipt(TResult result);

    Task<Result<TResult>> ReplayAsync(TCommand command, IdempotencyReceipt receipt, CancellationToken cancellationToken);
}

/// <summary>What is kept for replay: result reference and outcome only (no body, secret or presigned URL).</summary>
public sealed record IdempotencyReceipt(Guid? ResourceId, int StatusCode);

/// <summary>
/// Isolation scope of a key (Database Design <c>UNIQUE(workspace_id, actor_scope_hash, operation, idempotency_key)</c>).
/// The workspace is the one the pipeline authorized and entered, never a client value.
/// </summary>
public sealed record IdempotencyScope(Guid WorkspaceId, string ActorScope, string Operation, string Key)
{
    /// <summary>Hex SHA-256 of audience and subject, so the store never holds raw subject ids.</summary>
    public static string DigestActor(ICurrentActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var material = Encoding.UTF8.GetBytes($"{actor.Audience}\n{actor.SubjectId}");
        return Convert.ToHexStringLower(SHA256.HashData(material));
    }
}

public enum IdempotencyReservationStatus
{
    /// <summary>This caller owns the key and must Complete or Abandon it.</summary>
    Reserved,

    /// <summary>Same key, same fingerprint, completed: replay the receipt.</summary>
    Replay,

    /// <summary>Same key, different fingerprint: 409 IDEMPOTENCY_CONFLICT.</summary>
    Conflict,

    /// <summary>Same key, same fingerprint, still running: 409 OPERATION_IN_PROGRESS.</summary>
    InProgress,

    /// <summary>No durable store is available: fail closed (503).</summary>
    Unavailable,
}

public sealed record IdempotencyReservation(IdempotencyReservationStatus Status, Guid ReservationId = default, IdempotencyReceipt? Receipt = null);

/// <summary>
/// Idempotency store port. Implementations must make <see cref="ReserveAsync"/> atomic under concurrency
/// (exactly one <see cref="IdempotencyReservationStatus.Reserved"/> per live scope), compare the
/// fingerprint before the in-progress state, treat expired entries as absent and isolate scopes completely.
/// A durable implementation reserves in the same tenant transaction as the side effect (ADR-014 §4).
/// All implementations must pass <c>IdempotencyStoreContractTests</c>.
/// </summary>
public interface IIdempotencyStore
{
    Task<IdempotencyReservation> ReserveAsync(IdempotencyScope scope, ReadOnlyMemory<byte> fingerprint, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task CompleteAsync(IdempotencyScope scope, Guid reservationId, IdempotencyReceipt receipt, CancellationToken cancellationToken);

    Task AbandonAsync(IdempotencyScope scope, Guid reservationId, CancellationToken cancellationToken);
}

/// <summary>
/// The production default until the durable PostgreSQL store exists (owner decision 3, ADR-014): every
/// idempotent command fails closed with 503. Durable idempotency is not advertised.
/// </summary>
public sealed class UnavailableIdempotencyStore : IIdempotencyStore
{
    public Task<IdempotencyReservation> ReserveAsync(IdempotencyScope scope, ReadOnlyMemory<byte> fingerprint, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        Task.FromResult(new IdempotencyReservation(IdempotencyReservationStatus.Unavailable));

    public Task CompleteAsync(IdempotencyScope scope, Guid reservationId, IdempotencyReceipt receipt, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No idempotency store is available.");

    public Task AbandonAsync(IdempotencyScope scope, Guid reservationId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No idempotency store is available.");
}

public sealed class IdempotencyOptions
{
    /// <summary>Replay window; API guide §3 proposes 24 h. Domain unique keys still prevent duplicates beyond it.</summary>
    public TimeSpan ReplayWindow { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>Deterministic request digest: operation, route resource, canonical payload bytes and original If-Match.</summary>
public static class IdempotencyFingerprint
{
    public static byte[] Compute(string operation, string resource, ReadOnlySpan<byte> canonicalPayload, string? ifMatch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(resource);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, Encoding.UTF8.GetBytes(operation));
        AppendField(hash, Encoding.UTF8.GetBytes(resource));
        AppendField(hash, canonicalPayload);
        AppendField(hash, Encoding.UTF8.GetBytes(ifMatch ?? ""));
        return hash.GetHashAndReset();
    }

    // Length-prefixed fields: no two different inputs share an encoding.
    private static void AppendField(IncrementalHash hash, ReadOnlySpan<byte> field)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, field.Length);
        hash.AppendData(length);
        hash.AppendData(field);
    }
}

/// <summary>
/// Fourth pipeline stage, after authorization (a replay is re-authorized), validation and the transaction
/// (ADR-014 F04 amendment). Applies only to <see cref="IIdempotentCommand"/>s; requires an entered workspace
/// scope and an <b>active tenant unit of work</b>, so the reservation, business effect and receipt commit or
/// roll back together. Without one it fails closed (503).
/// </summary>
public sealed class IdempotencyBehavior<TRequest, TResult>(
    IIdempotencyStore store,
    ICurrentActor actor,
    IWorkspaceScope workspaceScope,
    ITenantUnitOfWork unitOfWork,
    IdempotencyOptions options,
    TimeProvider clock,
    IServiceProvider services) : IPipelineBehavior<TRequest, TResult>
    where TRequest : IRequest<TResult>
{
    public async Task<Result<TResult>> HandleAsync(TRequest request, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);

        if (request is not IIdempotentCommand idempotent)
        {
            return await next(cancellationToken).ConfigureAwait(false);
        }

        var workspaceId = workspaceScope.WorkspaceId
            ?? throw new InvalidOperationException("Idempotent commands require an authorized workspace scope.");
        if (!unitOfWork.IsActive)
        {
            return new Error(ErrorCodes.ServiceUnavailable); // the reservation must share the business transaction
        }
        var handler = ResolveIdempotentHandler();
        var key = idempotent.Idempotency;
        var scope = new IdempotencyScope(workspaceId, IdempotencyScope.DigestActor(actor), key.Operation, key.Key);

        // ADR-021 decision 7: a deferred request whose slot was never filled fails closed, before any reservation.
        if (!key.TryCopyFingerprint(out var fingerprint))
        {
            return new Error(ErrorCodes.InternalError);
        }

        var reservation = await store.ReserveAsync(scope, fingerprint, clock.GetUtcNow() + options.ReplayWindow, cancellationToken)
            .ConfigureAwait(false);

        switch (reservation.Status)
        {
            case IdempotencyReservationStatus.Replay:
                return await handler.ReplayAsync(request, reservation.Receipt!, cancellationToken).ConfigureAwait(false);
            case IdempotencyReservationStatus.Conflict:
                return new Error(ErrorCodes.IdempotencyConflict);
            case IdempotencyReservationStatus.InProgress:
                return new Error(ErrorCodes.OperationInProgress);
            case IdempotencyReservationStatus.Reserved:
                break;
            default:
                return new Error(ErrorCodes.ServiceUnavailable);
        }

        // If the handler throws, nothing here releases the key. With the durable store the reservation lives in
        // the same tenant unit of work as the effect, so TransactionBehavior's rollback removes both together
        // (ADR-014 F04 amendment A2/A3); no effect can be committed without its receipt.
        var result = await next(cancellationToken).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            await store.CompleteAsync(scope, reservation.ReservationId, handler.CreateReceipt(result.Value), CancellationToken.None)
                .ConfigureAwait(false);
        }
        else
        {
            // Handler contract: a failure Result means nothing was committed. Release the key so a corrected
            // retry can run.
            await store.AbandonAsync(scope, reservation.ReservationId, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    private IIdempotentHandler<TRequest, TResult> ResolveIdempotentHandler()
    {
        var handlerType = typeof(ICommandHandler<,>).MakeGenericType(typeof(TRequest), typeof(TResult));
        return services.GetService(handlerType) as IIdempotentHandler<TRequest, TResult>
            ?? throw new InvalidOperationException($"The handler of {typeof(TRequest).Name} must implement IIdempotentHandler.");
    }
}
