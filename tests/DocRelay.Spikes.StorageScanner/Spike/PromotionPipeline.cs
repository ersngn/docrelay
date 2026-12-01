namespace DocRelay.Spikes.StorageScanner.Spike;

/*
 * EXPERIMENTAL (D01-T01 spike). Worker-side flow of SAD §08: read the exact pinned version and verify it,
 * scan exactly those bytes, promote exactly those bytes. Any failure is final for this attempt (fail closed):
 * no clean object, hence no download grant. There is no quarantine bypass or manual release.
 */
public sealed class PromotionPipeline(StagingStore staging, IMalwareScanner scanner, CleanStore clean)
{
    public async Task<Outcome<CleanObject>> RunAsync(PinnedObject pinned, CancellationToken cancellationToken)
    {
        var read = await staging.ReadExactAsync(pinned, cancellationToken);
        if (read.Value is not { } bytes)
        {
            return Outcome<CleanObject>.Fail(read.Failure!.Value);
        }
        var scan = await scanner.ScanAsync(bytes, cancellationToken);
        if (scan.Verdict != ScanVerdict.Clean)
        {
            return Outcome<CleanObject>.Fail(scan.Failure ?? FailureCode.ScannerInvalidResponse);
        }
        var verdict = CleanVerdict.For(pinned, bytes, scan);
        if (verdict is null)
        {
            return Outcome<CleanObject>.Fail(FailureCode.IntegrityMismatch);
        }
        return await clean.PromoteAsync(verdict, bytes, cancellationToken);
    }
}
