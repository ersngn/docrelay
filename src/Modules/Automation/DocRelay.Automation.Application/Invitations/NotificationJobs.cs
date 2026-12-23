using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.Automation.Application.Invitations;

/// <summary>The module's job types (ADR-016 Amendment A2). Internal: no other module can schedule them (ADR-019 Amendment A1).</summary>
internal static class NotificationJobs
{
    /// <summary>One SMTP submission per attempt; an uncertain outcome ends the job and is never repeated. Values: owner decision OD-N01-8.</summary>
    public static readonly ModuleJobType SendInvitation = new("automation.send_invitation", JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous,
        maxAttempts: 8, retryBase: TimeSpan.FromMinutes(1), retryCap: TimeSpan.FromHours(2), executionBudget: TimeSpan.FromSeconds(25));

    /// <summary>Ends a notification that is still open when its payload expires, and erases the payload. It needs no key and no provider, so it runs in
    /// the default lane, also while email is switched off. Nothing else erases a secret that is never sent, so its attempts are spread over hours (random waits,
    /// about 13 hours together on average and 26 at most); the runtime's defaults would give up within minutes.</summary>
    public static readonly ModuleJobType ExpireNotification = new("automation.expire_notification", JobLane.Default, ExternalOutcomePolicy.None,
        maxAttempts: 20, retryBase: TimeSpan.FromMinutes(1), retryCap: TimeSpan.FromHours(2));
}
