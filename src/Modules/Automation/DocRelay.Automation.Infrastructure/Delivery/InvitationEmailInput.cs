using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Email;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>The composed email of one attempt; its text form is redacted (<see cref="ExternalStepInput"/>).</summary>
internal sealed class InvitationEmailInput(EmailMessage message) : ExternalStepInput
{
    public EmailMessage Message { get; } = message;
}
