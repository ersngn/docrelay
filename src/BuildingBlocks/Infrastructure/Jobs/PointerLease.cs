using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The lease of one claimed pointer while this Worker processes it: the heartbeat of ADR-016 §4.3, and a longer hold for a result that
/// must not be retried before a minimum delay (Amendment A2 §4.5; N01-R1). Both are the same token-fenced renewal with a length.
/// Renewals run one at a time, and after a hold every later heartbeat uses at least its length, so no heartbeat of this process shortens
/// it. (One the client gave up on before the hold, and that the server runs only after it, still could; ADR-016 A2 states that limit.)
/// </summary>
internal sealed class PointerLease(DispatchQueueClient queue, ClaimedPointer pointer, TimeSpan length) : IDisposable
{
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private TimeSpan _length = length;

    /// <summary>The heartbeat's renewal; false when the lease was lost.</summary>
    public Task<bool> RenewAsync(CancellationToken cancellationToken) => HoldAsync(TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// Keeps the pointer from being claimed for at least <paramref name="atLeast"/> from now, also when this process ends; false when the
    /// lease was lost. No attempt is used meanwhile: a claim is what counts one.
    /// </summary>
    public async Task<bool> HoldAsync(TimeSpan atLeast, CancellationToken cancellationToken)
    {
        await _renewing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _length = atLeast > _length ? atLeast : _length;
            return await queue.RenewAsync(pointer, _length, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _renewing.Release();
        }
    }

    public void Dispose() => _renewing.Dispose();
}
