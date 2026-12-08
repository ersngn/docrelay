namespace DocRelay.Identity.Application.Abuse;

/// <summary>The anonymous Identity operations with a shared per-client quota (ADR-015 Amendment A6).</summary>
public enum RequestQuotaOperation
{
    Register,
    VerifyEmail,
    ResendVerification,
}

/// <summary>The state of a client's fixed window after consuming one permit, by the database clock.</summary>
public sealed record QuotaConsumption(int PermitsUsed, DateTimeOffset WindowEndsAt, DateTimeOffset Now);

/// <summary>
/// Shared quota state, keyed by operation and a keyed hash of the client partition (never the address itself). Runs
/// inside the caller's control-plane transaction; consumption is atomic per partition across replicas.
/// </summary>
public interface IRequestQuotaStore
{
    Task<QuotaConsumption> ConsumeAsync(
        RequestQuotaOperation operation, string clientPartition, int permitLimit, TimeSpan window, CancellationToken cancellationToken);
}
