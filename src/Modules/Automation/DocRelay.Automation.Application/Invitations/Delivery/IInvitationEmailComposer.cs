using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>Turns the content of an invitation into the input of the one provider call.</summary>
public interface IInvitationEmailComposer
{
    /// <param name="content">The decrypted content.</param>
    /// <param name="jobId">The send job; it becomes the message's stable id (ADR-016 §8).</param>
    ExternalStepInput Compose(InvitationContent content, Guid jobId);
}
