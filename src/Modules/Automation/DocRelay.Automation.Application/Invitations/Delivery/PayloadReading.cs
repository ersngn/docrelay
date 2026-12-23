namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>The result of reading a payload; <see cref="Content"/> only for <see cref="PayloadReadingStatus.Read"/>.</summary>
public sealed record PayloadReading(PayloadReadingStatus Status, InvitationContent? Content = null)
{
    public override string ToString() => $"{nameof(PayloadReading)} {{ {Status} }}";
}
