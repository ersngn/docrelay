using System.Collections.Concurrent;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.Identity.Infrastructure.Outbound.Delivery;

namespace DocRelay.IntegrationTests.Email;

/// <summary>
/// An <see cref="IEmailSender"/> that records every submission and answers with a scripted outcome. It counts the
/// submissions in flight at once (the one-message-at-a-time detector) and can hold a submission until a gate opens,
/// ignoring the relay's budget token (a server that overstays).
/// </summary>
internal sealed class RecordingSender(Func<EmailMessage, int, SendOutcome>? outcome = null) : IEmailSender
{
    private int _inFlight;
    private int _maxInFlight;

    public ConcurrentQueue<EmailMessage> Sent { get; } = new();

    /// <summary>Set when a submission starts; tests wait on it.</summary>
    public SemaphoreSlim Started { get; } = new(0);

    /// <summary>When set, a submission waits for it (without observing cancellation) before answering.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public TimeSpan Delay { get; set; }

    /// <summary>When set, a gated submission observes the relay's token: cancelled → interrupted (as a real transport).</summary>
    public bool HonorCancellation { get; set; }

    public int MaxInFlight => Volatile.Read(ref _maxInFlight);

    public bool IsConfigured => true;

    public async Task<SendOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref _inFlight);
        int seen;
        while (now > (seen = Volatile.Read(ref _maxInFlight)) && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen)
        {
        }

        try
        {
            Started.Release();
            if (Gate is { } gate)
            {
                try
                {
                    await gate.Task.WaitAsync(TimeSpan.FromSeconds(60), HonorCancellation ? cancellationToken : TestContext.Current.CancellationToken);
                }
                catch (OperationCanceledException) when (HonorCancellation && cancellationToken.IsCancellationRequested)
                {
                    return SendOutcome.Transient("submission_interrupted");
                }
            }

            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, TestContext.Current.CancellationToken);
            }

            Sent.Enqueue(message);
            return (outcome ?? ((_, _) => SendOutcome.Accepted))(message, Sent.Count);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}

/// <summary>The real queue with injectable faults (ADR-015 A7 relay fault seams: ambiguous claim, failing finish, slow claim).</summary>
internal sealed class FaultyQueue(IOutboundMessageQueue inner) : IOutboundMessageQueue
{
    /// <summary>Throws after the claim committed (the claim's outcome looks ambiguous to the relay).</summary>
    public bool ThrowAfterClaim { get; set; }

    /// <summary>Throws instead of running the next completion.</summary>
    public bool ThrowOnComplete { get; set; }

    /// <summary>Delays the claim's result after it committed.</summary>
    public TimeSpan ClaimResultDelay { get; set; }

    public int Claims { get; private set; }

    public Task<int> SweepExhaustedAsync(int batch, CancellationToken cancellationToken) => inner.SweepExhaustedAsync(batch, cancellationToken);

    public async Task<ClaimedOutboundMessage?> ClaimAsync(IReadOnlyList<string> kinds, TimeSpan lease, CancellationToken cancellationToken)
    {
        var claimed = await inner.ClaimAsync(kinds, lease, cancellationToken);
        Claims += claimed is null ? 0 : 1;
        if (claimed is not null && ThrowAfterClaim)
        {
            ThrowAfterClaim = false;
            throw new TimeoutException("simulated: the claim's reply was lost after it committed");
        }

        if (ClaimResultDelay > TimeSpan.Zero)
        {
            await Task.Delay(ClaimResultDelay, cancellationToken);
        }

        return claimed;
    }

    public Task<bool> HasNewerAsync(ClaimedOutboundMessage message, CancellationToken cancellationToken) => inner.HasNewerAsync(message, cancellationToken);

    public Task<bool> CompleteAsync(ClaimedOutboundMessage message, CancellationToken cancellationToken)
    {
        if (ThrowOnComplete)
        {
            ThrowOnComplete = false;
            throw new TimeoutException("simulated: the completion's outcome is unknown");
        }

        return inner.CompleteAsync(message, cancellationToken);
    }

    public Task<bool> RetryAsync(ClaimedOutboundMessage message, TimeSpan backoff, string code, CancellationToken cancellationToken) =>
        inner.RetryAsync(message, backoff, code, cancellationToken);

    public Task<bool> DeadLetterAsync(ClaimedOutboundMessage message, string code, CancellationToken cancellationToken) =>
        inner.DeadLetterAsync(message, code, cancellationToken);
}
