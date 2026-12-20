namespace DocRelay.Billing.Contracts;

/// <summary>A quota dimension (B01 design §5.6). Wire values: <c>seats</c>, <c>active_collections</c>, <c>storage_bytes</c>.</summary>
public enum QuotaDimension
{
    Seats = 1,
    ActiveCollections = 2,
    StorageBytes = 3,
}

/// <summary>
/// How a reservation is admitted (criterion 4, OD-B01-5). <see cref="NewStart"/> is held to the limit on every dimension;
/// <see cref="ExistingDelivery"/> (storage for an already active recipient) may use the bounded allowance of the entitlement
/// and is accepted only with <see cref="QuotaDimension.StorageBytes"/>. Callers derive it from server state, never from client
/// input.
/// </summary>
public enum UsageAdmission
{
    NewStart = 1,
    ExistingDelivery = 2,
}

/// <summary>The answer of <see cref="IUsageReservations.ReserveAsync"/>.</summary>
public enum ReservationResult
{
    /// <summary>Reserved now: the counters changed once.</summary>
    Reserved = 1,

    /// <summary>This exact reservation (same key, dimension, admission, resource and quantity) is already reserved or committed.</summary>
    AlreadyApplied = 2,

    /// <summary>Over the bound: nothing changed. Consumers answer 409 <c>QUOTA_EXCEEDED</c>.</summary>
    Exceeded = 3,

    /// <summary>The workspace has no account or entitlement: nothing changed. Consumers answer 409 <c>PLAN_RESTRICTED</c>.</summary>
    NotProvisioned = 4,
}

/// <summary>
/// One reservation request. <paramref name="OperationKey"/> matches <c>^[A-Za-z0-9:._-]{1,176}$</c> and is derived by the caller
/// from resource, step and epoch; a key is never reused for another request. <paramref name="Quantity"/> is 1 to 10¹⁵, and
/// exactly 1 for <see cref="QuotaDimension.Seats"/> and <see cref="QuotaDimension.ActiveCollections"/>.
/// </summary>
public sealed record UsageReservationRequest(QuotaDimension Dimension, UsageAdmission Admission, Guid ResourceId, string OperationKey, long Quantity);

/// <summary>The outcome of a reservation; <see cref="ReservationId"/> is set for Reserved and AlreadyApplied.</summary>
public sealed record UsageReservationOutcome(ReservationResult Result, Guid? ReservationId);

/// <summary>
/// Quota reservations of the <b>current authorized workspace</b> on Billing-owned counters (B01 design §5.6), evaluated <b>inside
/// the caller's tenant unit of work</b> under row locks in the declared lock order (§5.7). Every member throws before any data
/// access without an active unit of work or an entered workspace; a precondition violation throws
/// <see cref="ArgumentException"/> or <see cref="InvalidOperationException"/> (a programming error: the transaction rolls back).
/// Callers (convention, checked by each consumer story): command handling only, after <c>IEntitlementQuery.CheckAsync</c>
/// returned Granted, never on an idempotent replay; they lock their own resource first.
/// </summary>
public interface IUsageReservations
{
    Task<UsageReservationOutcome> ReserveAsync(UsageReservationRequest request, CancellationToken cancellationToken);

    /// <summary>True: reserved → committed. False: already committed. Throws for an unknown or released key.</summary>
    Task<bool> CommitAsync(string operationKey, CancellationToken cancellationToken);

    /// <summary>True: reserved or committed → released. False: already released. Throws for an unknown key.</summary>
    Task<bool> ReleaseAsync(string operationKey, CancellationToken cancellationToken);
}
