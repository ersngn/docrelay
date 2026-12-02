using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Budget;

/// <summary>
/// Wraps a role port so that every provider request first reserves its worst-case cost (H-11) and is refused
/// after a stop (H-14). A refused reservation returns <see cref="ProviderResponse.NotAttempted"/>, which can never
/// pass a case. Storage charges are conservative: a refused write stays charged (no definitive "nothing stored"
/// signal is assumed). Presigning is free but impossible after a stop.
/// </summary>
public sealed class BudgetedS3Port(IS3Port inner, RequestBudget budget, StopController stop) : IS3Port
{
    /// <summary>Upper bound used for unversioned/versioned GET downloads when the size is not known in advance.</summary>
    public const long MaxGetBytes = 25_000_001;

    public RoleAlias Identity => inner.Identity;

    /// <summary>The wrapped adapter (for disposal by the session pool).</summary>
    internal IS3Port Inner => inner;

    public Task<PutResult> PutAsync(PutRequest request, CancellationToken ct) =>
        Run(Write(request.Body.LongLength, 1), t => inner.PutAsync(request, t), r => new PutResult(r, null), ct);

    public Task<ReadResult> GetVersionAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        Run(Read(MaxGetBytes), t => inner.GetVersionAsync(bucket, key, versionId, t), r => new ReadResult(r, null, null), ct, r => r.Body?.LongLength ?? 0);

    public Task<ReadResult> GetLatestAsync(string bucket, string key, CancellationToken ct) =>
        Run(Read(MaxGetBytes), t => inner.GetLatestAsync(bucket, key, t), r => new ReadResult(r, null, null), ct, r => r.Body?.LongLength ?? 0);

    public Task<HeadResult> HeadAsync(string bucket, string key, string? versionId, bool checksumMode, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, checksumMode ? 1 : 0), t => inner.HeadAsync(bucket, key, versionId, checksumMode, t),
            r => new HeadResult(r, null, null, null, false, null, null, null), ct);

    public Task<CountResult> CountVersionsAsync(string bucket, string keyPrefix, CancellationToken ct) =>
        Run(List(), t => inner.CountVersionsAsync(bucket, keyPrefix, t), r => new CountResult(r, null), ct);

    public Task<CountResult> CountMultipartUploadsAsync(string bucket, string keyPrefix, CancellationToken ct) =>
        Run(List(), t => inner.CountMultipartUploadsAsync(bucket, keyPrefix, t), r => new CountResult(r, null), ct);

    public IReadOnlyList<string> SignedHeaderNamesWhenSupported(string bucket, string key, long contentLength, string checksumSha256Base64)
    {
        ThrowIfStopped();
        return inner.SignedHeaderNamesWhenSupported(bucket, key, contentLength, checksumSha256Base64);
    }

    public Task<ProviderResponse> ListObjectsAsync(string bucket, string prefix, CancellationToken ct) =>
        Run(List(), t => inner.ListObjectsAsync(bucket, prefix, t), r => r, ct);

    public Task<(ProviderResponse Response, IReadOnlyList<string>? Names)> ListBucketsAsync(string namePrefix, CancellationToken ct) =>
        Run(List(), t => inner.ListBucketsAsync(namePrefix, t), r => (r, (IReadOnlyList<string>?)null), ct);

    public Task<ProviderResponse> DeleteVersionAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        Run(Delete(0), t => inner.DeleteVersionAsync(bucket, key, versionId, t), r => r, ct);

    public Task<ProviderResponse> DeleteLatestAsync(string bucket, string key, CancellationToken ct) =>
        Run(Delete(1), t => inner.DeleteLatestAsync(bucket, key, t), r => r, ct);

    public Task<ProviderResponse> PutVersionTagsAsync(string bucket, string key, string versionId, IReadOnlyDictionary<string, string> tags, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.PutClass, 0, 0, 0, 0, 0), t => inner.PutVersionTagsAsync(bucket, key, versionId, tags, t), r => r, ct);

    public Task<TagResult> GetVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0), t => inner.GetVersionTagsAsync(bucket, key, versionId, t), r => new TagResult(r, null), ct);

    public Task<ProviderResponse> DeleteVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        Run(Delete(0), t => inner.DeleteVersionTagsAsync(bucket, key, versionId, t), r => r, ct);

    public Task<PutResult> CopyVersionAsync(string sourceBucket, string sourceKey, string sourceVersionId, string destinationBucket, string destinationKey, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.PutClass, 0, 0, 1, MaxGetBytes, 2),
            t => inner.CopyVersionAsync(sourceBucket, sourceKey, sourceVersionId, destinationBucket, destinationKey, t), r => new PutResult(r, null), ct);

    public Task<ConfigResult> GetBucketConfigAsync(string bucket, BucketConfigKind kind, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0), t => inner.GetBucketConfigAsync(bucket, kind, t), r => new ConfigResult(r, null), ct);

    public Task<AttributesResult> GetObjectAttributesAsync(string bucket, string key, string versionId, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 1), t => inner.GetObjectAttributesAsync(bucket, key, versionId, t), r => new AttributesResult(r, null, null), ct);

    public Task<(ProviderResponse Response, BucketConfigSnapshot? Snapshot)> ReadConfigSnapshotAsync(string bucket, BucketConfigKind kind, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0), t => inner.ReadConfigSnapshotAsync(bucket, kind, t), r => (r, (BucketConfigSnapshot?)null), ct);

    public Task<ProviderResponse> WriteEquivalentConfigAsync(string bucket, BucketConfigSnapshot snapshot, CancellationToken ct) =>
        Run(new OperationCost(RequestClass.PutClass, 0, 0, 0, 0, 0), t => inner.WriteEquivalentConfigAsync(bucket, snapshot, t), r => r, ct);

    public SensitiveGrant PresignBoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime)
    {
        ThrowIfStopped();
        return inner.PresignBoundPut(bucket, key, contentLength, checksumSha256Base64, lifetime);
    }

    public SensitiveGrant PresignBoundPutForAgeBoundTest(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime)
    {
        ThrowIfStopped();
        return inner.PresignBoundPutForAgeBoundTest(bucket, key, contentLength, checksumSha256Base64, lifetime);
    }

    public SensitiveGrant PresignVersionGetForAgeBoundTest(string bucket, string key, string versionId, TimeSpan lifetime)
    {
        ThrowIfStopped();
        return inner.PresignVersionGetForAgeBoundTest(bucket, key, versionId, lifetime);
    }

    public SensitiveGrant PresignLatestGetForMarkerCheck(string bucket, string key, TimeSpan lifetime)
    {
        ThrowIfStopped();
        return inner.PresignLatestGetForMarkerCheck(bucket, key, lifetime);
    }

    public SensitiveGrant PresignVersionGet(string bucket, string key, string versionId, TimeSpan lifetime, string? contentDisposition, string? cacheControl)
    {
        ThrowIfStopped();
        return inner.PresignVersionGet(bucket, key, versionId, lifetime, contentDisposition, cacheControl);
    }

    public Task<GrantResponse> SendGrantAsync(SensitiveGrant grant, GrantRequest request, CancellationToken ct)
    {
        var method = request.MethodOverride?.Method ?? grant.Method;
        var bytes = request.Body?.LongLength ?? 0;
        OperationCost? cost = method switch
        {
            "PUT" => Write(bytes, 1),
            "POST" => Write(bytes, 1),
            "GET" => Read(MaxGetBytes),
            "HEAD" => new OperationCost(RequestClass.GetClass, 0, 0, 0, 0, 0),
            "DELETE" => Delete(1), // a DELETE without versionId creates a delete marker
            _ => null,
        };
        if (cost is null)
        {
            return Task.FromResult(new GrantResponse(ProviderResponse.NotAttempted, null, null, null, null, null));
        }

        return Run(cost, t => inner.SendGrantAsync(grant, request, t), r => new GrantResponse(r, null, null, null, null, null), ct, r => r.BodyLength ?? 0);
    }

    public Task<ProviderResponse> AnonymousAsync(HttpMethod method, string bucket, string? key, CancellationToken ct)
    {
        var cost = method == HttpMethod.Put ? Write(16, 1) : method == HttpMethod.Get && key is null ? List() : Read(MaxGetBytes);
        return Run(cost, t => inner.AnonymousAsync(method, bucket, key, t), r => r, ct);
    }

    private static OperationCost Write(long bytes, long kms) => new(RequestClass.PutClass, bytes, 0, 1, bytes, kms);

    private static OperationCost Read(long maxBytes) => new(RequestClass.GetClass, 0, maxBytes, 0, 0, 1);

    private static OperationCost List() => new(RequestClass.ListClass, 0, 0, 0, 0, 0);

    private static OperationCost Delete(long newObjects) => new(RequestClass.DeleteClass, 0, 0, newObjects, 0, 0);

    private void ThrowIfStopped()
    {
        if (stop.IsStopped)
        {
            throw new InvalidOperationException("no grant may be created after stop activation");
        }
    }

    /// <summary>OFFLINE TESTS ONLY: runs after the reservation and before the final dispatch check, to
    /// exercise a stop that arrives between them.</summary>
    internal Action? BeforeDispatch { get; set; }

    private async Task<T> Run<T>(OperationCost cost, Func<CancellationToken, Task<T>> call, Func<ProviderResponse, T> notAttempted, CancellationToken ct, Func<T, long>? downloaded = null)
    {
        if (stop.IsStopped)
        {
            return notAttempted(ProviderResponse.NotAttempted);
        }

        var (reservation, _) = budget.TryReserve(cost);
        if (reservation is null)
        {
            return notAttempted(ProviderResponse.NotAttempted);
        }

        BeforeDispatch?.Invoke();

        // Final dispatch boundary (CR-RTH-04): the stop check and the in-flight registration are one atomic step.
        using var ticket = stop.TryBeginDispatch();
        if (ticket is null)
        {
            reservation.CancelUndispatched();
            return notAttempted(ProviderResponse.NotAttempted);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        T result;
        try
        {
            result = await call(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Dispatched, then cancelled: it may have reached AWS. The reservation stays fully charged.
            return notAttempted(ProviderResponse.Infrastructure(ResponseKind.Cancelled));
        }

        if (downloaded is not null && cost.MaxDownloadBytes > 0)
        {
            reservation.SettleDownload(Math.Min(downloaded(result), cost.MaxDownloadBytes));
        }

        return result;
    }
}
