using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>H-10 evidence safety and H-14 stop behaviour. All secrets below are synthetic.</summary>
public sealed class EvidenceAndStopTests
{
    private const string SyntheticPresigned =
        "https://drtest-bucket.s3.eu-central-1.amazonaws.com/ws/k?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=AS" + "IASYNTHETIC0000000%2F20270115%2Feu-central-1%2Fs3%2Faws4_request&X-Amz-Signature=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef&X-Amz-Security-Token=FwoGZXIvYXdzEsyntheticsessiontokenvalue1234567890";

    [Theory]
    [InlineData(SyntheticPresigned)]
    [InlineData("failed: X-Amz-Signature=abc123&X-Amz-Expires=300")]
    [InlineData("Authorization: AWS4-HMAC-SHA256 Credential=AK" + "IASYNTHETIC1234567/...")]
    [InlineData("cookie: dr_session=synthetic-cookie-value")]
    [InlineData("account 000000000000 denied")]
    [InlineData("arn:aws:iam::000000000000:role/drtest/drtest-upload-signer")]
    [InlineData("token FwoGZXIvYXdzEsyntheticsessiontokenvalue1234567890abcdef")]
    [InlineData("operator alice.example@example.com")]
    [InlineData("encoded %68%74%74%70%73%3A%2F%2F")]
    [InlineData("account 1234-5678-9012 in console format")]
    [InlineData("drtest-d01-20261201-ab12-stg.s3.eu-central-1.amazonaws.com/stop-probe/d01-20261201-ab12/001")]
    [InlineData("role drtest-upload-signer failed")]
    [InlineData("IQoJb3JpZ2luX2VjEJr%2BabcdEFGHijkl%2FmnopQRSTuvwxABCDEFGH%2Bijklmnop")]
    [InlineData("Authorization Bearer synthetic-bearer-value")]
    public void Sensitive_fragments_never_survive_sanitization(string text)
    {
        var sanitized = EvidenceSanitizer.Sanitize(text);

        Assert.False(EvidenceSanitizer.ContainsSensitive(sanitized), sanitized);
        Assert.DoesNotContain("X-Amz-Signature=", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ASIA", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Multiline_and_nested_exception_text_is_flattened_and_sanitized()
    {
        var nested = new InvalidOperationException("outer\nfailed at " + SyntheticPresigned, new IOException("inner\r\nAuthorization: Bearer synthetic"));
        var sanitized = EvidenceSanitizer.Sanitize(nested + "\n" + nested.InnerException);

        Assert.DoesNotContain('\n', sanitized);
        Assert.False(EvidenceSanitizer.ContainsSensitive(sanitized));
        Assert.True(sanitized.Length <= EvidenceSanitizer.MaxLength);
    }

    private static EvidenceRecord Record(EvidenceClass cls, bool real = false, string reason = "ok", string runId = "offline-test") =>
        new(runId, "RV-04.2", "abcdef0", "phase-1", "upl", "refused", CaseStatus.Passed, cls, 403, ErrorCodes.SignatureDoesNotMatch,
            DenyDetail.None, "passed", 0, "not-applicable", 12, 1, 1, 10, 0, new string('0', 64), reason, real);

    [Fact]
    public void Fake_or_offline_results_can_never_be_written_as_remote_evidence()
    {
        var writer = new EvidenceWriter(new StringWriter());

        Assert.Throws<InvalidOperationException>(() => writer.Write(Record(EvidenceClass.VerifiedRemoteSynthetic)));
        Assert.Throws<InvalidOperationException>(() => writer.Write(Record(EvidenceClass.VerifiedRemoteSynthetic, real: false, runId: Synthetic.RunId)));
    }

    [Fact]
    public void Evidence_output_contains_no_secret_even_on_failure_paths()
    {
        var output = new StringWriter();
        var writer = new EvidenceWriter(output);

        writer.Write(Record(EvidenceClass.Failed, reason: "SDK threw: " + SyntheticPresigned) with
        {
            CaseId = "RV-01; DROP",
            IdentityAlias = "arn:aws:iam::000000000000:role/x",
            ErrorCode = "<Message>" + SyntheticPresigned + "</Message>",
            ManifestSha256 = "account 000000000000",
            Expected = "Cookie: XSRF-TOKEN=synthetic",
        });
        var text = output.ToString();

        Assert.False(EvidenceSanitizer.ContainsSensitive(text), text);
        Assert.Contains("\"caseId\":\"[redacted]\"", text, StringComparison.Ordinal);
        Assert.Contains("\"errorCode\":\"Unrecognized\"", text, StringComparison.Ordinal);
        Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Evidence_serialization_is_deterministic()
    {
        var a = new StringWriter();
        var b = new StringWriter();
        new EvidenceWriter(a).Write(Record(EvidenceClass.OfflineFakeOnly));
        new EvidenceWriter(b).Write(Record(EvidenceClass.OfflineFakeOnly));

        Assert.Equal(a.ToString(), b.ToString());
    }

    [Fact]
    public void Grants_never_reveal_their_url_through_tostring()
    {
        var grant = new SensitiveGrant(new Uri(SyntheticPresigned), "PUT", Synthetic.Now);
        var probe = new ProbeGrant(new Uri(SyntheticPresigned), "stop-probe/x/001", StopProbe.Payload, "c", Synthetic.Now);

        Assert.DoesNotContain("amazonaws", grant.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("amazonaws", probe.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(typeof(SensitiveGrant).GetProperties(), p => p.GetMethod?.IsPublic == true && p.PropertyType == typeof(Uri));
    }

    private sealed class ScriptedProbe(Queue<ProviderResponse> responses) : IProbeTransport
    {
        public int Mints { get; private set; }

        public int Sends { get; private set; }

        public Task<ProbeGrant> MintAsync(string key, byte[] payload, TimeSpan lifetime, DateTimeOffset mintedAt, CancellationToken ct)
        {
            Mints++;
            return Task.FromResult(new ProbeGrant(new Uri($"https://b.s3.eu-central-1.amazonaws.com/{key}?X-Amz-Signature=00"), key, payload, "c", mintedAt));
        }

        public Task<ProbeSend> SendAsync(Uri grant, ProbeGrant probe, CancellationToken ct)
        {
            Sends++;
            var response = responses.Dequeue();
            return Task.FromResult(new ProbeSend(response, response.Kind == ResponseKind.Success ? $"v{Sends:D4}concrete" : null));
        }
    }

    private static (StopProbe Probe, ScriptedProbe Transport, StopController Stop, FakeClock Clock, RequestBudget Budget) Probe(params ProviderResponse[] responses)
    {
        var clock = new FakeClock(Synthetic.Now);
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, clock);
        var stop = new StopController(budget);
        var transport = new ScriptedProbe(new Queue<ProviderResponse>(responses));
        return (new StopProbe(transport, budget, stop, clock, Synthetic.RunId, (_, _) => Task.CompletedTask), transport, stop, clock, budget);
    }

    [Fact]
    public async Task Attributed_access_denied_after_stop_is_stop_effective()
    {
        var (probe, transport, stop, _, _) = Probe(ProviderResponse.Ok(), ProviderResponse.Error(403, ErrorCodes.AccessDenied, DenyDetail.ExplicitDenyIdentityPolicy));
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(CaseStatus.Passed, (await probe.RunPositiveControlAsync(ct)).Status);
        await probe.RefreshAsync(ct);
        stop.RequestStop();

        var result = await probe.VerifyStopAsync(ct);

        Assert.Equal(ProbeVerdict.StopEffective, result.Verdict);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(4, transport.Mints);
    }

    [Theory]
    [InlineData(DenyDetail.Unknown, ProbeVerdict.DeniedCauseUnproven)]
    [InlineData(DenyDetail.KmsDenied, ProbeVerdict.DeniedCauseUnproven)]
    [InlineData(DenyDetail.ExplicitDenyServiceControlPolicy, ProbeVerdict.StopEffective)]
    public async Task Stop_attribution_requires_the_stop_control(DenyDetail detail, ProbeVerdict expected)
    {
        var (probe, _, stop, _, _) = Probe(ProviderResponse.Ok(), ProviderResponse.Error(403, ErrorCodes.AccessDenied, detail));
        var ct = TestContext.Current.CancellationToken;
        await probe.RunPositiveControlAsync(ct);
        await probe.RefreshAsync(ct);
        stop.RequestStop();

        Assert.Equal(expected, (await probe.VerifyStopAsync(ct)).Verdict);
    }

    [Fact]
    public async Task A_probe_that_still_succeeds_uses_at_most_three_fresh_grants_and_reports_not_yet_effective()
    {
        var (probe, transport, stop, _, budget) = Probe(ProviderResponse.Ok(), ProviderResponse.Ok(), ProviderResponse.Ok(), ProviderResponse.Ok(), ProviderResponse.Ok());
        var ct = TestContext.Current.CancellationToken;
        await probe.RunPositiveControlAsync(ct);
        await probe.RefreshAsync(ct);
        stop.RequestStop();

        var result = await probe.VerifyStopAsync(ct);

        Assert.Equal(ProbeVerdict.StillAllowed, result.Verdict);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(4, transport.Sends);
        Assert.Equal(4, budget.Snapshot().ProbeObjects);
    }

    [Theory]
    [InlineData(ErrorCodes.SignatureDoesNotMatch)]
    [InlineData(ErrorCodes.BadDigest)]
    [InlineData(ErrorCodes.ExpiredToken)]
    public async Task Unrelated_refusals_are_inconclusive(string code)
    {
        var (probe, _, stop, _, _) = Probe(ProviderResponse.Ok(), RemoteErrorClassifier.FromProviderError(403, code, null));
        var ct = TestContext.Current.CancellationToken;
        await probe.RunPositiveControlAsync(ct);
        await probe.RefreshAsync(ct);
        stop.RequestStop();

        Assert.Equal(ProbeVerdict.Inconclusive, (await probe.VerifyStopAsync(ct)).Verdict);
    }

    [Fact]
    public async Task Stale_grants_are_inconclusive_and_no_grant_is_minted_after_stop()
    {
        var (probe, transport, stop, clock, _) = Probe(ProviderResponse.Ok());
        var ct = TestContext.Current.CancellationToken;
        await probe.RunPositiveControlAsync(ct);
        await probe.RefreshAsync(ct);
        stop.RequestStop();
        clock.Advance(StopProbe.MaxGrantAge);

        var result = await probe.VerifyStopAsync(ct);

        Assert.Equal(ProbeVerdict.Inconclusive, result.Verdict);
        Assert.Equal(1, transport.Sends);
        await Assert.ThrowsAsync<InvalidOperationException>(() => probe.RefreshAsync(ct));
        Assert.Equal(4, transport.Mints);
    }

    [Fact]
    public async Task Without_a_positive_control_or_held_grants_verification_is_never_a_pass()
    {
        var (probe, _, stop, _, _) = Probe();
        stop.RequestStop();
        Assert.Equal(ProbeVerdict.Inconclusive, (await probe.VerifyStopAsync(TestContext.Current.CancellationToken)).Verdict);

        var (lost, _, lostStop, _, _) = Probe(ProviderResponse.Ok());
        await lost.RunPositiveControlAsync(TestContext.Current.CancellationToken);
        lostStop.RequestStop();
        Assert.Equal(ProbeVerdict.NoGrantAvailable, (await lost.VerifyStopAsync(TestContext.Current.CancellationToken)).Verdict);
    }

    [Fact]
    public async Task After_stop_the_budgeted_port_sends_no_request_and_creates_no_grant()
    {
        var world = new FakeS3World();
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var port = new BudgetedS3Port(world.Port(RoleAlias.Upl), budget, stop);
        stop.RequestStop();

        var put = await port.PutAsync(new PutRequest("b", "k", [1, 2, 3]), TestContext.Current.CancellationToken);

        Assert.Equal(ResponseKind.NotAttempted, put.Response.Kind);
        Assert.Empty(world.Requests);
        Assert.Throws<InvalidOperationException>(() => port.PresignBoundPut("b", "k", 3, "c", TimeSpan.FromMinutes(1)));
        Assert.True(stop.Token.IsCancellationRequested);
    }

    [Fact]
    public void Canonical_json_ignores_member_order_and_whitespace_but_not_array_order_or_duplicates()
    {
        Assert.Equal(CanonicalJson.Sha256Hex("{\"b\":1,\"a\":[1,2]}"), CanonicalJson.Sha256Hex("{ \"a\" : [1,2], \"b\":1 }"));
        Assert.NotEqual(CanonicalJson.Sha256Hex("{\"a\":[1,2]}"), CanonicalJson.Sha256Hex("{\"a\":[2,1]}"));
        Assert.NotEqual(CanonicalJson.Sha256Hex("{\"a\":\"x\"}"), CanonicalJson.Sha256Hex("{\"a\":[\"x\"]}"));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => CanonicalJson.Canonicalize("{\"a\":1,\"a\":2}"));
    }

    [Theory]
    [InlineData(GrantMutation.AlterSignature, "X-Amz-Signature")]
    [InlineData(GrantMutation.AlterDate, "X-Amz-Date")]
    [InlineData(GrantMutation.AlterExpires, "X-Amz-Expires")]
    [InlineData(GrantMutation.AlterSignedHeaders, "X-Amz-SignedHeaders")]
    public void Each_tamper_changes_exactly_one_signed_parameter(GrantMutation mutation, string parameter)
    {
        var original = new Uri("https://b.s3.eu-central-1.amazonaws.com/ws/k?X-Amz-Date=20270115T100000Z&X-Amz-Expires=300&X-Amz-SignedHeaders=content-length%3Bhost&X-Amz-Signature=abc0");
        var tampered = GrantTamper.Apply(original, mutation, null, null);
        string[] Parts(Uri u) => u.Query.TrimStart('?').Split('&');

        var changed = Parts(original).Zip(Parts(tampered)).Where(p => p.First != p.Second).ToList();

        Assert.Single(changed);
        Assert.StartsWith(parameter + "=", changed[0].First, StringComparison.Ordinal);
        Assert.Equal(original.AbsolutePath, tampered.AbsolutePath);
    }

    [Fact]
    public void Signed_header_names_are_extracted_without_values() =>
        Assert.Equal(["content-length", "host", "x-amz-checksum-sha256"],
            GrantTamper.SignedHeaderNames(new Uri("https://b.s3.eu-central-1.amazonaws.com/k?X-Amz-SignedHeaders=content-length%3Bhost%3Bx-amz-checksum-sha256")));

    [Fact]
    public async Task The_x08_positive_control_requires_a_concrete_stored_version()
    {
        var (probe, _, _, _, _) = Probe(ProviderResponse.Ok());
        var noVersion = new StopProbe(new NoVersionTransport(), new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now)),
            new StopController(new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now))), new FakeClock(Synthetic.Now), Synthetic.RunId);

        Assert.Equal(CaseStatus.Passed, (await probe.RunPositiveControlAsync(TestContext.Current.CancellationToken)).Status);
        Assert.Equal(CaseStatus.Failed, (await noVersion.RunPositiveControlAsync(TestContext.Current.CancellationToken)).Status);
    }

    private sealed class NoVersionTransport : IProbeTransport
    {
        public Task<ProbeGrant> MintAsync(string key, byte[] payload, TimeSpan lifetime, DateTimeOffset mintedAt, CancellationToken ct) =>
            Task.FromResult(new ProbeGrant(new Uri($"https://b.s3.eu-central-1.amazonaws.com/{key}?X-Amz-Signature=00"), key, payload, "c", mintedAt));

        public Task<ProbeSend> SendAsync(Uri grant, ProbeGrant probe, CancellationToken ct) =>
            Task.FromResult(new ProbeSend(ProviderResponse.Ok(), "null"));
    }

    [Fact]
    public async Task An_expired_probe_grant_is_inconclusive_not_cause_unproven()
    {
        var (probe, _, stop, _, _) = Probe(ProviderResponse.Ok(), ProviderResponse.Error(403, ErrorCodes.AccessDenied, DenyDetail.RequestExpired));
        var ct = TestContext.Current.CancellationToken;
        await probe.RunPositiveControlAsync(ct);
        await probe.RefreshAsync(ct);
        stop.RequestStop();

        Assert.Equal(ProbeVerdict.Inconclusive, (await probe.VerifyStopAsync(ct)).Verdict);
    }

    [Fact]
    public async Task Probe_storage_is_released_only_on_a_definitive_refusal()
    {
        var (probe, _, stop, _, budget) = Probe(ProviderResponse.Ok(), ProviderResponse.Error(500, ErrorCodes.Unrecognized));
        var ct = TestContext.Current.CancellationToken;
        await probe.RunPositiveControlAsync(ct);
        await probe.RefreshAsync(ct);
        stop.RequestStop();
        await probe.VerifyStopAsync(ct);

        Assert.Equal(2, budget.Snapshot().StoredObjects);
    }
}
