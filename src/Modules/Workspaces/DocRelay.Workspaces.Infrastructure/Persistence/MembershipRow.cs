using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.Workspaces.Infrastructure.Persistence;

/// <summary>
/// Persistence row of <c>workspace.memberships</c> (Database Design §08, ADR-015 §3; W01): one membership per workspace
/// and user. W01 writes only the creator's initial active owner membership; role, status and download changes are W04's.
/// </summary>
public sealed class MembershipRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid UserId { get; set; }

    public string Role { get; set; } = "";

    public string Status { get; set; } = "active";

    public bool CanDownload { get; set; }

    public long Version { get; set; } = 1;

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Persistence row of <c>workspace.settings</c> (Database Design §08; W01 creates the defaults, W02 edits them). Retention and
/// link lifetime are NULL = not configured (owner decision D-3): every later operation that needs them must refuse.
/// </summary>
public sealed class SettingsRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public string DefaultAccessPolicy { get; set; } = "link_only";

    public bool OwnerMfaRequired { get; set; }

    public int? RetentionDays { get; set; }

    public int? LinkTtlHours { get; set; }

    /// <summary>W02 (OD-W02-2, ADR-023): the default reminder policy; only null until N02 provides validation.</summary>
    public Guid? DefaultReminderPolicyId { get; set; }

    public string Locale { get; set; } = "";

    public long Version { get; set; } = 1;

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Persistence row of the control-plane reservation <c>workspace.creation_requests</c> (ADR-015 §3/§5). Not a tenant row:
/// <see cref="CreatedWorkspaceId"/> is the reserved id of a workspace that may not exist yet (no registry FK). Only
/// <c>docrelay_control</c> holds privileges on it; <see cref="WorkspacesDbContext"/> maps it for the migration only.
/// </summary>
public sealed class CreationRequestRow
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string IdempotencyKey { get; set; } = "";

    public byte[] RequestHash { get; set; } = [];

    public Guid CreatedWorkspaceId { get; set; }

    public string Status { get; set; } = "pending";

    public short? StatusCode { get; set; }

    public Guid? LeaseToken { get; set; }

    public DateTimeOffset? LeaseUntil { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The directory columns of a registry row that <c>docrelay_control</c> may read (ADR-015 §3); read only.</summary>
public sealed class DirectoryWorkspaceRow
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Slug { get; set; } = "";

    public string Status { get; set; } = "";

    public string Locale { get; set; } = "";
}

/// <summary>The membership columns that <c>docrelay_control</c> may read (<c>membership_self</c>); read only.</summary>
public sealed class DirectoryMembershipRow
{
    public Guid WorkspaceId { get; set; }

    public Guid UserId { get; set; }

    public string Role { get; set; } = "";

    public string Status { get; set; } = "";
}
