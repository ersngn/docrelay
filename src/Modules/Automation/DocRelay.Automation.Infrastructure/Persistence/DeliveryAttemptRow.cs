using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.Automation.Infrastructure.Persistence;

/// <summary>Persistence row of <c>automation.delivery_attempts</c>: one per planned provider call; it is the call's durable marker (N01 design §4.3).</summary>
public sealed class DeliveryAttemptRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid NotificationId { get; set; }

    /// <summary>The number of the job attempt that made the call.</summary>
    public int AttemptNo { get; set; }

    public string Provider { get; set; } = "";

    public string? ProviderMessageId { get; set; }

    public string Status { get; set; } = "";

    public string? ErrorCode { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
