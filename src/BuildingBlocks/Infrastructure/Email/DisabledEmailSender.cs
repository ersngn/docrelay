namespace DocRelay.BuildingBlocks.Infrastructure.Email;

/// <summary>
/// The fail-closed sender when no usable SMTP configuration exists (ADR-015 §8): not configured, sends nothing and never
/// reports acceptance. <see cref="Reason"/> names why (a setting name, never a value).
/// </summary>
public sealed class DisabledEmailSender(string reason) : IEmailSender
{
    public string Reason { get; } = reason;

    public bool IsConfigured => false;

    public Task<SendOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(SendOutcome.Transient("sender_disabled", serverUnavailable: true, definitelyNotAccepted: true));
}
