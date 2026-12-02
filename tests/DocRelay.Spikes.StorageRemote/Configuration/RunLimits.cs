namespace DocRelay.Spikes.StorageRemote.Configuration;

/// <summary>
/// Phase 1 usage limits (storage-remote-validation-resource-budget.md §2.1). Byte limits use DECIMAL units
/// (5 GB = 5,000,000,000 bytes), which is the smaller, conservative reading. These are harness limits, not a
/// billing cap: AWS enforces none of them.
/// </summary>
public sealed record RunLimits(
    long MaxPutClassRequests,
    long MaxGetClassRequests,
    long MaxStoredObjects,
    long MaxStoredBytes,
    long MaxDownloadedBytes,
    long MaxEstimatedKmsRequests,
    long MaxProbeObjects,
    int MaxRunMinutes)
{
    /// <summary>The approved maxima. A manifest or run configuration may only be stricter.</summary>
    public static RunLimits ApprovedPhase1Maxima { get; } = new(
        MaxPutClassRequests: 40_000,
        MaxGetClassRequests: 100_000,
        MaxStoredObjects: 200,
        MaxStoredBytes: 5_000_000_000,
        MaxDownloadedBytes: 10_000_000_000,
        MaxEstimatedKmsRequests: 100_000,
        MaxProbeObjects: 10,
        MaxRunMinutes: 48 * 60);

    public IReadOnlyList<string> Violations(RunLimits maxima)
    {
        var problems = new List<string>();
        Check(nameof(MaxPutClassRequests), MaxPutClassRequests, maxima.MaxPutClassRequests);
        Check(nameof(MaxGetClassRequests), MaxGetClassRequests, maxima.MaxGetClassRequests);
        Check(nameof(MaxStoredObjects), MaxStoredObjects, maxima.MaxStoredObjects);
        Check(nameof(MaxStoredBytes), MaxStoredBytes, maxima.MaxStoredBytes);
        Check(nameof(MaxDownloadedBytes), MaxDownloadedBytes, maxima.MaxDownloadedBytes);
        Check(nameof(MaxEstimatedKmsRequests), MaxEstimatedKmsRequests, maxima.MaxEstimatedKmsRequests);
        Check(nameof(MaxProbeObjects), MaxProbeObjects, maxima.MaxProbeObjects);
        Check(nameof(MaxRunMinutes), MaxRunMinutes, maxima.MaxRunMinutes);
        if (MaxProbeObjects >= MaxStoredObjects)
        {
            problems.Add("MaxProbeObjects must be smaller than MaxStoredObjects");
        }

        return problems;

        void Check(string name, long value, long max)
        {
            if (value <= 0)
            {
                problems.Add($"{name} must be positive");
            }
            else if (value > max)
            {
                problems.Add($"{name} exceeds the approved maximum");
            }
        }
    }
}
