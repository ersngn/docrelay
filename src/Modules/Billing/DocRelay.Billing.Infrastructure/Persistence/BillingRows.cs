using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.Billing.Infrastructure.Persistence;

/// <summary>Global catalogue row of <c>billing.plans</c> (no workspace; read-only at runtime).</summary>
public sealed class PlanRow
{
    public Guid Id { get; set; }

    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>False until commercial sign-off activates a plan (OD-B01-1 b): an inactive plan is never offered.</summary>
    public bool Active { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(PlanRow)} {{ {Id} }}";
}

/// <summary>Global catalogue row of <c>billing.plan_versions</c>: an immutable revision of a plan's limits and features.</summary>
public sealed class PlanVersionRow
{
    public Guid Id { get; set; }

    public Guid PlanId { get; set; }

    public int Revision { get; set; }

    public int ActiveCollectionLimit { get; set; }

    public int SeatLimit { get; set; }

    public long StorageLimitBytes { get; set; }

    /// <summary>Canonical JSON: <c>{"operations":[…],"storageOverageBasisPoints":n}</c> (design §5.2).</summary>
    public string Features { get; set; } = "";

    /// <summary>
    /// When the revision was published (offered), or null while it is an unpublished hypothesis (OD-B01-1 b: every seeded
    /// revision). Only published revisions of active plans are listed; a trial may reference an unpublished revision.
    /// </summary>
    public DateTimeOffset? PublishedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(PlanVersionRow)} {{ {Id} }}";
}

/// <summary>Global catalogue row of <c>billing.prices</c>: an immutable regional price of a plan version.</summary>
public sealed class PriceRow
{
    public Guid Id { get; set; }

    public Guid PlanVersionId { get; set; }

    public string Region { get; set; } = "";

    public string Currency { get; set; } = "";

    public string IntervalCode { get; set; } = "";

    public long AmountMinor { get; set; }

    public string? Provider { get; set; }

    public string? ProviderPriceId { get; set; }

    public DateTimeOffset ValidFrom { get; set; }

    public DateTimeOffset? ValidTo { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(PriceRow)} {{ {Id} }}";
}

/// <summary>Tenant row of <c>billing.subscriptions</c> (design §5.2, §5.3).</summary>
public sealed class SubscriptionRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid PriceId { get; set; }

    public string Status { get; set; } = "";

    public string Provider { get; set; } = "";

    public string? ProviderSubscriptionId { get; set; }

    public DateTimeOffset PeriodStart { get; set; }

    public DateTimeOffset PeriodEnd { get; set; }

    public DateTimeOffset? TrialEnd { get; set; }

    public DateTimeOffset? GraceUntil { get; set; }

    public bool CancelAtPeriodEnd { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public DateTimeOffset? ProviderUpdatedAt { get; set; }

    public long Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(SubscriptionRow)} {{ {Id} }}";
}

/// <summary>Tenant row of <c>billing.entitlements</c>: the limits and features snapshot of the workspace's subscription.</summary>
public sealed class EntitlementRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid SubscriptionId { get; set; }

    public Guid PlanVersionId { get; set; }

    public int ActiveCollectionLimit { get; set; }

    public int SeatLimit { get; set; }

    public long StorageLimitBytes { get; set; }

    public string Features { get; set; } = "";

    public long Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(EntitlementRow)} {{ {Id} }}";
}

/// <summary>Tenant row of <c>billing.usage_accounts</c>: one counter pair per quota dimension.</summary>
public sealed class UsageAccountRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public string Dimension { get; set; } = "";

    public long Committed { get; set; }

    public long Reserved { get; set; }

    public long Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(UsageAccountRow)} {{ {Id} }}";
}

/// <summary>Tenant row of <c>billing.usage_reservations</c> (written by B01-T02's reservation port).</summary>
public sealed class UsageReservationRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid UsageAccountId { get; set; }

    public Guid ResourceId { get; set; }

    public string IdempotencyKey { get; set; } = "";

    /// <summary><c>new_start</c> or <c>existing_delivery</c> (design §5.2, an addition to the reference schema).</summary>
    public string Admission { get; set; } = "";

    public long Quantity { get; set; }

    public string Status { get; set; } = "";

    public DateTimeOffset? ExpiresAt { get; set; }

    public long Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(UsageReservationRow)} {{ {Id} }}";
}

/// <summary>Tenant row of <c>billing.usage_ledger</c>: one append-only row per counter change.</summary>
public sealed class UsageLedgerRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid UsageAccountId { get; set; }

    public Guid? ReservationId { get; set; }

    public string OperationKey { get; set; } = "";

    public long CommittedDelta { get; set; }

    public long ReservedDelta { get; set; }

    public string ReasonCode { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(UsageLedgerRow)} {{ {Id} }}";
}
