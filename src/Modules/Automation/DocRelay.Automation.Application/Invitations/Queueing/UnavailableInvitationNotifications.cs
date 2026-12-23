using DocRelay.Automation.Contracts;

namespace DocRelay.Automation.Application.Invitations.Queueing;

/// <summary>
/// The port in every host but the API: it writes nothing and answers <see cref="InvitationQueueStatus.Unavailable"/>. The Worker therefore never
/// holds the class that encrypts and could create a key (N01 design §4.2).
/// </summary>
public sealed class UnavailableInvitationNotifications : IInvitationNotifications
{
    public Task<InvitationQueueResult> QueueAsync(InvitationRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new InvitationQueueResult(InvitationQueueStatus.Unavailable, null));
}
