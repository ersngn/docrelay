namespace DocRelay.Identity.Application.Abuse;

/// <summary>
/// Shared quota state, keyed by operation and a keyed hash of the client partition (never the address itself). Runs
/// inside the caller's control-plane transaction; consumption is atomic per partition across replicas.
/// </summary>
public interface IRequestQuotaStore
{
    Task<QuotaConsumption> ConsumeAsync(
        RequestQuotaOperation operation, string clientPartition, int permitLimit, TimeSpan window, CancellationToken cancellationToken);
}
