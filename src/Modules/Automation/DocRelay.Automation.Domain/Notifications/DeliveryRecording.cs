namespace DocRelay.Automation.Domain.Notifications;

/// <summary>What is being recorded on a notification: one attempt's result, or its end without one.</summary>
public abstract record DeliveryRecording
{
    private DeliveryRecording()
    {
    }

    /// <summary>The result of attempt <paramref name="AttemptNo"/>.</summary>
    public sealed record Attempted(int AttemptNo, DeliveryResult Result, bool IsLastAttempt) : DeliveryRecording;

    /// <summary>The job that would send it ended without a result; <paramref name="JobCode"/> says why.</summary>
    public sealed record Finalized(string JobCode) : DeliveryRecording;

    /// <summary>The payload's lifetime ended.</summary>
    public sealed record Expired : DeliveryRecording;
}
