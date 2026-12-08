namespace DocRelay.Identity.Infrastructure.Abuse;

/// <summary>
/// One row of <c>identity.request_quotas</c>: a client partition's current fixed window for one operation (ADR-015
/// Amendment A6). Modelled for the schema only; reads and writes are the reviewed statements of
/// <see cref="RequestQuotaStore"/> (RS-26, RS-27). The partition is a keyed hash, never an address.
/// </summary>
internal sealed class RequestQuotaWindow
{
    public string Operation { get; private set; } = "";

    public byte[] PartitionHash { get; private set; } = [];

    public DateTimeOffset WindowEndsAt { get; private set; }

    public int PermitsUsed { get; private set; }
}
