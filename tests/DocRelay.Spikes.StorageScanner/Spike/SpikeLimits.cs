namespace DocRelay.Spikes.StorageScanner.Spike;

/// <summary>EXPERIMENTAL (D01-T01 spike). Application-level bounds taken from the canonical contract.</summary>
public static class SpikeLimits
{
    /// <summary>
    /// API_Specification.md (recipient uploads): "Upload size 25,000,000 bytes"; OpenAPI <c>maxBytes: 25000000</c>.
    /// Decimal bytes, not MiB. The scanner engine keeps its own, larger safety limits (StreamMaxLength 30M).
    /// Provider-side upload size enforcement is NOT provided by this spike (D01-T02 / D02).
    /// </summary>
    public const long MaxFileBytes = 25_000_000;
}
