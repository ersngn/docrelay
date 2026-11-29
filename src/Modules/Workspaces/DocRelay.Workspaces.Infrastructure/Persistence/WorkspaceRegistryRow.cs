namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>Wire/database values of <c>workspace_status</c> (Database Design §09).</summary>
public enum WorkspaceRegistryStatus
{
    Active,
    Suspended,
    DeletionPending,
    Deleted,
}

/// <summary>
/// Persistence row of the tenant registry <c>workspace.workspaces</c> (Database Design §08, ADR-015 §1, W00).
/// <para>Its <see cref="Id"/> <b>is</b> the tenant boundary. The row is visible only when
/// <c>app.workspace_id</c> equals it (RLS <c>tenant_scope</c>, runtime role only) and through the named
/// <see cref="WorkspacesDbContext.RegistryFilterName"/> EF filter. It is deliberately not an
/// <c>ITenantRow</c>, because it has no <c>workspace_id</c>.</para>
/// <para>W00 is schema only: the runtime role has SELECT and nothing else. Creation (W01 bootstrap, with an
/// application-generated UUIDv7) and updates (W02) arrive with their own stories.</para>
/// </summary>
public sealed class WorkspaceRegistryRow
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Slug { get; set; } = "";

    public WorkspaceRegistryStatus Status { get; set; } = WorkspaceRegistryStatus.Active;

    public string Locale { get; set; } = "";

    public string TimeZone { get; set; } = "";

    public string BillingCountry { get; set; } = "";

    public DateTimeOffset? CountryVerifiedAt { get; set; }

    public string Currency { get; set; } = "";

    public string RegionCode { get; set; } = "";

    public long Version { get; set; } = 1;

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
