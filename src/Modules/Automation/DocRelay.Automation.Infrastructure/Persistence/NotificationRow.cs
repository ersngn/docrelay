using DocRelay.BuildingBlocks.Infrastructure.Persistence;

namespace DocRelay.Automation.Infrastructure.Persistence;

/// <summary>Persistence row of <c>automation.notifications</c> (N01 design §4.3). Never printed: it holds an address.</summary>
public sealed class NotificationRow : ITenantRow
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid? CollectionId { get; set; }

    public string Kind { get; set; } = "";

    public string DeliveryAddress { get; set; } = "";

    public string Locale { get; set; } = "";

    public string Status { get; set; } = "";

    public string DedupKey { get; set; } = "";

    /// <summary>The encrypted content, link secret included; null in every final state (<c>ck_notifications_payload_erased</c>).</summary>
    public byte[]? ProtectedPayload { get; set; }

    public DateTimeOffset? PayloadExpiresAt { get; set; }

    public string? LastErrorCode { get; set; }

    public DateTimeOffset? SentAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public override string ToString() => $"{nameof(NotificationRow)} {{ redacted }}";
}
