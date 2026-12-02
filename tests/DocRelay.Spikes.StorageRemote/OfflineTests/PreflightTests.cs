using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>Execution preflight X-00..X-08 ordering and fail-closed behaviour, with spy adapters (no network).</summary>
public sealed class PreflightTests
{
    private sealed class SpyIdentity(IdentityResult result, List<string> calls) : IIdentityVerifier
    {
        public Task<IdentityResult> GetCallerIdentityAsync(CancellationToken ct)
        {
            calls.Add("identity");
            return Task.FromResult(result);
        }
    }

    private sealed class SpyInspector(InspectionResult result, string name, List<string> calls)
        : IKeyInspector, IRoleInspector, IInventoryInspector, IGovernanceInspector
    {
        public Task<InspectionResult> VerifyKeysAsync(ResourceManifest manifest, CancellationToken ct) => Record();

        public Task<InspectionResult> VerifyRolesAsync(ResourceManifest manifest, CancellationToken ct) => Record();

        public Task<InspectionResult> VerifyTaggedInventoryAsync(ResourceManifest manifest, CancellationToken ct) => Record();

        public Task<InspectionResult> VerifyAnalyzerAsync(ResourceManifest manifest, CancellationToken ct) => Record();

        private Task<InspectionResult> Record()
        {
            calls.Add(name);
            return Task.FromResult(result);
        }
    }

    private sealed class SpyProbeTransport(List<string> calls, ProviderResponse response) : IProbeTransport
    {
        public Task<ProbeGrant> MintAsync(string key, byte[] payload, TimeSpan lifetime, DateTimeOffset mintedAt, CancellationToken ct)
        {
            calls.Add("probe-mint");
            return Task.FromResult(new ProbeGrant(new Uri($"https://b.s3.eu-central-1.amazonaws.com/{key}?X-Amz-Signature=00"), key, payload, "x", mintedAt));
        }

        public Task<ProbeSend> SendAsync(Uri grant, ProbeGrant probe, CancellationToken ct)
        {
            calls.Add("probe-send");
            return Task.FromResult(new ProbeSend(response, response.Kind == ResponseKind.Success ? "v0001concrete" : null));
        }
    }

    private static readonly CallerIdentity RightCaller =
        new(Synthetic.Account, $"arn:aws:sts::{Synthetic.Account}:assumed-role/AWSReservedSSO_DrSandboxTestRunner_0123abcd/operator-session");

    private static GateDecision OpenGate()
    {
        var (env, files) = Synthetic.OptIn();
        return new RemoteExecutionGate(env, files, new FakeClock(Synthetic.Now)).Evaluate();
    }

    private static (ExecutionPreflight Preflight, List<string> Calls) Build(
        GateDecision gate, IdentityResult identity, InspectionResult? keys = null, Func<RoleAlias, IS3Port?>? session = null)
    {
        var calls = new List<string>();
        var ok = InspectionResult.Pass("ok");
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var ports = new PreflightPorts(
            new SpyIdentity(identity, calls),
            (role, _) =>
            {
                calls.Add($"session:{RoleAliases.Name(role)}");
                var port = session?.Invoke(role);
                return Task.FromResult((port, port is null ? DependencyBlocks.Sts : "ok"));
            },
            new SpyInspector(keys ?? ok, "keys", calls),
            new SpyInspector(ok, "roles", calls),
            new SpyInspector(ok, "inventory", calls),
            new SpyInspector(ok, "governance", calls),
            _ =>
            {
                calls.Add("session:probe-uploader");
                return Task.FromResult<(IProbeTransport?, string)>((new SpyProbeTransport(calls, ProviderResponse.Ok()), "ok"));
            },
            transport => new StopProbe(transport, budget, stop, new FakeClock(Synthetic.Now), Synthetic.RunId));
        return (new ExecutionPreflight(gate, ports, t => calls.Add("trace:" + t)), calls);
    }

    [Fact]
    public async Task A_closed_gate_runs_no_network_stage()
    {
        var (preflight, calls) = Build(new GateDecision(GateState.Invalid, ["x"]), new IdentityResult(false, "", RightCaller));

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.Empty(calls);
        Assert.Equal(GateResult.Failed, report.Gates[0].Result);
        Assert.All(report.Gates.Skip(1), g => Assert.Equal(GateResult.NotReached, g.Result));
    }

    [Fact]
    public async Task Blocked_identity_stops_at_X01_and_reaches_no_s3_iam_kms_or_probe_operation()
    {
        var blocked = await new BlockedIdentityVerifier().GetCallerIdentityAsync(TestContext.Current.CancellationToken);
        var (preflight, calls) = Build(OpenGate(), blocked);

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["trace:X-01", "identity"], calls);
        Assert.Equal(GateResult.Blocked, report.Gates.Single(g => g.Id == "X-01").Result);
        Assert.All(report.Gates.Where(g => g.Id is not ("X-00" or "X-01")), g => Assert.Equal(GateResult.NotReached, g.Result));
        Assert.False(report.AllPassed);
    }

    [Theory]
    [InlineData("111111111111", "arn:aws:sts::111111111111:assumed-role/AWSReservedSSO_DrSandboxTestRunner_ab/s")]
    [InlineData(Synthetic.Account, "arn:aws:sts::000000000000:assumed-role/AWSReservedSSO_DrSandboxSetupAdmin_ab/s")]
    [InlineData(Synthetic.Account, "arn:aws:sts::000000000000:assumed-role/drtest-upload-signer/s")]
    [InlineData(Synthetic.Account, "arn:aws:iam::000000000000:user/someone")]
    public async Task Identity_mismatch_fails_X01_before_any_resource_operation(string account, string arn)
    {
        var (preflight, calls) = Build(OpenGate(), new IdentityResult(false, "", new CallerIdentity(account, arn)));

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(GateResult.Failed, report.Gates.Single(g => g.Id == "X-01").Result);
        Assert.DoesNotContain(calls, c => c.StartsWith("session:", StringComparison.Ordinal) || c.StartsWith("probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_an_observer_session_X03_is_blocked_and_nothing_is_written()
    {
        var (preflight, calls) = Build(OpenGate(), new IdentityResult(false, "", RightCaller));

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(GateResult.Blocked, report.Gates.Single(g => g.Id == "X-03").Result);
        Assert.DoesNotContain(calls, c => c.StartsWith("probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_key_check_stops_before_inventory_roles_governance_and_the_first_write()
    {
        var observer = new ConfigPort(RoleAlias.Obs);
        var (preflight, calls) = Build(OpenGate(), new IdentityResult(false, "", RightCaller), InspectionResult.Fail("key policy differs"),
            role => role == RoleAlias.Obs ? observer : null);

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(GateResult.Passed, report.Gates.Single(g => g.Id == "X-03").Result);
        Assert.Equal(GateResult.Failed, report.Gates.Single(g => g.Id == "X-04").Result);
        Assert.DoesNotContain("inventory", calls);
        Assert.DoesNotContain(calls, c => c.StartsWith("probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task All_gates_pass_in_order_and_the_probe_write_comes_last()
    {
        var observer = new ConfigPort(RoleAlias.Obs);
        var (preflight, calls) = Build(OpenGate(), new IdentityResult(false, "", RightCaller), session: role => role == RoleAlias.Obs ? observer : null);

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.True(report.AllPassed, string.Join("; ", report.Gates.Select(g => $"{g.Id}={g.Result}:{g.Reason}")));
        Assert.Equal(ExecutionPreflight.GateIds, report.Gates.Select(g => g.Id));
        var writeIndex = calls.IndexOf("probe-send");
        Assert.True(writeIndex > calls.IndexOf("governance"));
        Assert.Equal(calls.Count - 1, writeIndex);
        Assert.False(observer.Writes > 0);
    }

    [Fact]
    public async Task A_changed_bucket_configuration_fails_X03()
    {
        var observer = new ConfigPort(RoleAlias.Obs) { PolicyJson = "{\"Statement\":[]}" };
        var (preflight, _) = Build(OpenGate(), new IdentityResult(false, "", RightCaller), session: role => role == RoleAlias.Obs ? observer : null);

        var report = await preflight.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(GateResult.Failed, report.Gates.Single(g => g.Id == "X-03").Result);
        Assert.Contains("Policy differs", report.Gates.Single(g => g.Id == "X-03").Reason, StringComparison.Ordinal);
    }

    /// <summary>Observer double returning the synthetic reviewed document for every hashed configuration.</summary>
    private sealed class ConfigPort(RoleAlias identity) : IS3Port
    {
        public string? PolicyJson { get; init; }

        public int Writes { get; private set; }

        public RoleAlias Identity => identity;

        public Task<ConfigResult> GetBucketConfigAsync(string bucket, BucketConfigKind kind, CancellationToken ct)
        {
            string? json = kind switch
            {
                BucketConfigKind.Versioning => "{\"status\":\"Enabled\"}",
                BucketConfigKind.Tags => Synthetic.Json(Synthetic.Tags()),
                BucketConfigKind.Cors when !bucket.Contains("-stg-", StringComparison.Ordinal) => null,
                BucketConfigKind.Policy when PolicyJson is not null => PolicyJson,
                _ => MatchingDocument,
            };
            return Task.FromResult(new ConfigResult(ProviderResponse.Ok(), json));
        }

        public Task<(ProviderResponse Response, IReadOnlyList<string>? Names)> ListBucketsAsync(string namePrefix, CancellationToken ct) =>
            Task.FromResult((ProviderResponse.Ok(), (IReadOnlyList<string>?)Synthetic.Manifest().Buckets.Select(b => b.Name).Order(StringComparer.Ordinal).ToList()));

        // The synthetic manifest's hashes are those of Synthetic.ConfigDocument.
        private static string MatchingDocument => Synthetic.ConfigDocument;

        public Task<PutResult> PutAsync(PutRequest request, CancellationToken ct)
        {
            Writes++;
            throw new InvalidOperationException("the observer never writes");
        }

        public Task<ReadResult> GetVersionAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReadResult> GetLatestAsync(string bucket, string key, CancellationToken ct) => throw new NotSupportedException();

        public Task<HeadResult> HeadAsync(string bucket, string key, string? versionId, bool checksumMode, CancellationToken ct) => throw new NotSupportedException();

        public Task<CountResult> CountVersionsAsync(string bucket, string keyPrefix, CancellationToken ct) => throw new NotSupportedException();

        public Task<CountResult> CountMultipartUploadsAsync(string bucket, string keyPrefix, CancellationToken ct) => throw new NotSupportedException();

        public Task<AttributesResult> GetObjectAttributesAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<(ProviderResponse Response, BucketConfigSnapshot? Snapshot)> ReadConfigSnapshotAsync(string bucket, BucketConfigKind kind, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> WriteEquivalentConfigAsync(string bucket, BucketConfigSnapshot snapshot, CancellationToken ct) => throw new NotSupportedException();

        public IReadOnlyList<string> SignedHeaderNamesWhenSupported(string bucket, string key, long contentLength, string checksumSha256Base64) => throw new NotSupportedException();

        public Task<ProviderResponse> ListObjectsAsync(string bucket, string prefix, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> DeleteVersionAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> DeleteLatestAsync(string bucket, string key, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> PutVersionTagsAsync(string bucket, string key, string versionId, IReadOnlyDictionary<string, string> tags, CancellationToken ct) => throw new NotSupportedException();

        public Task<TagResult> GetVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> DeleteVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<PutResult> CopyVersionAsync(string sourceBucket, string sourceKey, string sourceVersionId, string destinationBucket, string destinationKey, CancellationToken ct) => throw new NotSupportedException();

        public SensitiveGrant PresignBoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignBoundPutForAgeBoundTest(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignVersionGetForAgeBoundTest(string bucket, string key, string versionId, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignLatestGetForMarkerCheck(string bucket, string key, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignVersionGet(string bucket, string key, string versionId, TimeSpan lifetime, string? contentDisposition, string? cacheControl) => throw new NotSupportedException();

        public Task<GrantResponse> SendGrantAsync(SensitiveGrant grant, GrantRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> AnonymousAsync(HttpMethod method, string bucket, string? key, CancellationToken ct) => throw new NotSupportedException();
    }
}
