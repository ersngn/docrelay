using DocRelay.Automation.Infrastructure.Protection;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using Microsoft.Extensions.Options;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>
/// The gate of the email lane (N01 design §4.6), checked before every claim: the switch, the SMTP settings, the recipient origin and the key ring. While
/// one is missing nothing is claimed and no attempt is used; the messages stay queued until they expire. The reason names a setting, never a value.
/// </summary>
internal sealed class InvitationEmailGate(IOptionsMonitor<InvitationDeliveryOptions> options, IEmailSender sender, RecipientLinks links, InvitationPayloadReader payloads)
    : IJobLaneGate
{
    public string? ClosedReason() =>
        !options.CurrentValue.IsEnabled ? $"{InvitationDeliveryOptions.SectionName}:{nameof(InvitationDeliveryOptions.Enabled)} (off)"
        : !sender.IsConfigured ? $"{SmtpOptions.SectionName} ({(sender as DisabledEmailSender)?.Reason ?? "not usable"})"
        : !links.HasOrigin ? $"{InvitationDeliveryOptions.SectionName}:{nameof(InvitationDeliveryOptions.RecipientOrigin)} (missing or not an origin)"
        : payloads.NotReadyReason();
}
