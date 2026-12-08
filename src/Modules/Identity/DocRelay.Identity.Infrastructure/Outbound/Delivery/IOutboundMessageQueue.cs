namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

/// <summary>
/// The relay's view of the mailer lease protocol (ADR-015 §3, Amendment A7). <see cref="OutboundMessageQueue"/> is the
/// only implementation; the port exists so the relay's behaviour under an ambiguous claim, a failing finish or a slow
/// claim can be tested by decorating the real queue. Each member is one autocommit statement: confirmed when it returns,
/// ambiguous when it throws.
/// </summary>
public interface IOutboundMessageQueue
{
    Task<int> SweepExhaustedAsync(int batch, CancellationToken cancellationToken);

    Task<ClaimedOutboundMessage?> ClaimAsync(IReadOnlyList<string> kinds, TimeSpan lease, CancellationToken cancellationToken);

    Task<bool> HasNewerAsync(ClaimedOutboundMessage message, CancellationToken cancellationToken);

    Task<bool> CompleteAsync(ClaimedOutboundMessage message, CancellationToken cancellationToken);

    Task<bool> RetryAsync(ClaimedOutboundMessage message, TimeSpan backoff, string code, CancellationToken cancellationToken);

    Task<bool> DeadLetterAsync(ClaimedOutboundMessage message, string code, CancellationToken cancellationToken);
}
