namespace DocRelay.Automation.Contracts;

/// <summary>The answer of <see cref="IInvitationNotifications.QueueAsync"/>. Only <see cref="Queued"/> is success; there is no default value.</summary>
public enum InvitationQueueStatus
{
    /// <summary>The invitation and its jobs are part of the caller's transaction.</summary>
    Queued = 1,

    /// <summary>An invitation for this collection and link epoch exists, whatever became of it. Nothing was written, and this is not a success: the
    /// existing one can have failed, or hold another address or link. The caller fails its operation.</summary>
    Duplicate = 2,

    /// <summary>The invitation cannot be encrypted now. Nothing was written; the caller fails its operation (503).</summary>
    Unavailable = 3,
}
