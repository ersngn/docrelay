namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>
/// The Worker's delivery settings for notification emails (section <c>Automation:EmailDelivery</c>; N01 design §4.6). They are read again before every
/// claim, so a change in a reloadable source acts before the next email; an environment variable needs a Worker restart.
/// </summary>
public sealed class InvitationDeliveryOptions
{
    public const string SectionName = "Automation:EmailDelivery";

    /// <summary>The kill switch (SAD §14), separate from Identity's email: only <c>true</c> lets the lane claim. Anything else, a missing or misspelled value
    /// included, means off.</summary>
    public string? Enabled { get; set; }

    /// <summary>The portal's public origin (scheme, host, port): the only base of recipient links.</summary>
    public string? RecipientOrigin { get; set; }

    internal bool IsEnabled => bool.TryParse(Enabled, out var on) && on;
}
