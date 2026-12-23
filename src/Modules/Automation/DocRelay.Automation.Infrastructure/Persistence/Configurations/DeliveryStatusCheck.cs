namespace DocRelay.Automation.Infrastructure.Persistence.Configurations;

/// <summary>The canonical <c>delivery_status</c> values, for both tables.</summary>
internal static class DeliveryStatusCheck
{
    public const string Sql = "status IN ('queued', 'sending', 'sent', 'delivered', 'bounced', 'failed', 'suppressed', 'cancelled')";
}
