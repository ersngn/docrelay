namespace DocRelay.Automation.Contracts;

/// <summary>
/// Queues invitation emails of the <b>current authorized workspace</b> (N01 design §4.2), <b>inside the caller's tenant unit of work</b>: the
/// notification, its send job and its expiry job commit or roll back with the caller's change. No email is sent here; the Worker sends it after the
/// commit, at most once per notification.
/// <list type="bullet">
/// <item>Without an active unit of work or an entered workspace it throws before any data access.</item>
/// <item>Input that can never be sent (unknown language or zone, an address the mail server would be refused with, an expired link) throws
/// <see cref="ArgumentException"/> with the field's name, never its value. Callers validate before.</item>
/// <item>For any status but <see cref="InvitationQueueStatus.Queued"/> nothing was written and the caller fails its operation. A concurrent call with the
/// same key fails on the unique constraint and rolls its caller back.</item>
/// </list>
/// Callers (convention, checked by each consumer story): one new secret per link epoch, its hash stored in the same transaction; never on an
/// idempotent replay. A queued email says nothing about delivery, and a failed one never proves that the recipient did not get the link.
/// </summary>
public interface IInvitationNotifications
{
    Task<InvitationQueueResult> QueueAsync(InvitationRequest request, CancellationToken cancellationToken);
}
