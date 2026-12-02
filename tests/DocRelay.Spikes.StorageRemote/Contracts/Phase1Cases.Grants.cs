using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Results;
using static DocRelay.Spikes.StorageRemote.Clients.RoleAlias;

namespace DocRelay.Spikes.StorageRemote.Contracts;

/// <summary>Signed-grant cases (matrix §2: RV-13.1–13.5, RV-16, RV-18). Upload grants ≤ 15 minutes, download grants
/// 1–5 minutes. Expiry is not revocation (R21). No grant URL ever leaves memory.</summary>
public static partial class Phase1Cases
{
    private static IReadOnlyList<IContractCase> GrantCases { get; } =
    [
        Case("RV-13.1", [Upl, Obs], Rv13_1),
        Case("RV-13.2", [Upl, Sv, Pe, Dl], Rv13_2),
        Case("RV-13.3", [Upl, Sv, Pe, Dl, Obs], Rv13_3),
        Case("RV-13.4", [Upl, Gp, Obs, Dl, Sv, Pe], Rv13_4),
        Case("RV-13.5", [Upl, UplAlt, Obs], Rv13_5),
        Case("RV-16", [Upl, Sv, Pe, Dl], Rv16),
        Case("RV-18", [Upl, Gp, Obs], Rv18),
    ];

    private static GrantRequest SendBody(byte[] body) =>
        new(GrantMutation.None, null, null, body, BodyMode.ContentLength,
            new Dictionary<string, string> { ["x-amz-checksum-sha256"] = Payloads.Sha256Base64(body) });

    // RV-13.1: an upload grant is refused after expiry. Positive control: a twin grant used in time.
    private static async Task<CaseOutcome> Rv13_1(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(128, 1311);
        var upl = c.As(Upl);
        var twin = upl.PresignBoundPut(c.Bucket(Stg), c.NewKey("RV-13.1-control"), body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(1));
        var control = CaseEvaluator.EvaluatePositive((await upl.SendGrantAsync(twin, SendBody(body), ct)).Response, true);
        var key = c.NewKey("RV-13.1");
        var grant = upl.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(1));
        await c.Delay(TimeSpan.FromSeconds(75), ct);
        return await NegativeWithUnchangedCount(c, control, Stg, key, async () => (await upl.SendGrantAsync(grant, SendBody(body), ct)).Response,
            DenyAttributed("an expired grant is AccessDenied 'Request has expired'", [DenyDetail.RequestExpired], AccessDenied), ct);
    }

    // RV-13.2: a download grant is refused after expiry (lifetime 1 minute, the minimum allowed).
    private static async Task<CaseOutcome> Rv13_2(CaseContext c, CancellationToken ct)
    {
        var (seed, version, key) = await SeedCleanAsync(c, "RV-13.2", ct);
        if (version is null)
        {
            return seed;
        }

        var dl = c.As(Dl);
        var twin = dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(1), null, null);
        var control = CaseEvaluator.EvaluatePositive((await dl.SendGrantAsync(twin, new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null), ct)).Response, true);
        var grant = dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(1), null, null);
        await c.Delay(TimeSpan.FromSeconds(75), ct);
        return CaseEvaluator.EvaluateNegative(control, (await dl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null), ct)).Response,
            DenyAttributed("an expired grant is AccessDenied 'Request has expired'", [DenyDetail.RequestExpired], AccessDenied), true);
    }

    // RV-13.3: the s3:signatureAge bucket-policy bounds. The grants are deliberately LONGER than the bounds (upload
    // 20 min vs 900,000 ms; download 10 min vs 300,000 ms) and used after the bound but before expiry, with 1-hour
    // signer sessions, so the refusal can only come from the bucket policy (not expiry, not session end).
    private static async Task<CaseOutcome> Rv13_3(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(128, 1331);
        var upl = c.As(Upl);
        var key = c.NewKey("RV-13.3");
        var grant = upl.PresignBoundPutForAgeBoundTest(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(20));
        var twin = upl.PresignBoundPutForAgeBoundTest(c.Bucket(Stg), c.NewKey("RV-13.3-control"), body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(20));
        var uploadControl = CaseEvaluator.EvaluatePositive((await upl.SendGrantAsync(twin, SendBody(body), ct)).Response, true);

        var (seed, cleanVersion, cleanKey) = await SeedCleanAsync(c, "RV-13.3", ct);
        if (cleanVersion is null)
        {
            return CaseEvaluator.Combine([uploadControl, seed]);
        }

        var dl = c.As(Dl);
        var download = dl.PresignVersionGetForAgeBoundTest(c.Bucket(Cln), cleanKey, cleanVersion, TimeSpan.FromMinutes(10));
        var downloadTwin = dl.PresignVersionGetForAgeBoundTest(c.Bucket(Cln), cleanKey, cleanVersion, TimeSpan.FromMinutes(10));
        var get = new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null);
        var downloadControl = CaseEvaluator.EvaluatePositive((await dl.SendGrantAsync(downloadTwin, get, ct)).Response, true);
        var policyDeny = DenyAttributed("the signature-age bucket-policy statement denies", [DenyDetail.ExplicitDenyResourcePolicy], AccessDenied);

        await c.Delay(TimeSpan.FromSeconds(305), ct);
        var downloadAfterBound = CaseEvaluator.EvaluateNegative(downloadControl, (await dl.SendGrantAsync(download, get, ct)).Response, policyDeny, true);
        await c.Delay(TimeSpan.FromSeconds(600), ct);
        var uploadAfterBound = await NegativeWithUnchangedCount(c, uploadControl, Stg, key, async () => (await upl.SendGrantAsync(grant, SendBody(body), ct)).Response, policyDeny, ct);
        return CaseEvaluator.Combine([uploadControl, downloadControl, downloadAfterBound, uploadAfterBound]);
    }

    // RV-13.4: tampering with method, bucket, key, signature, date, expiry or signed headers is refused. Grants are
    // signed by gp (broad object rights) so the refusal is attributable to the signature, not to IAM (TMP-06).
    private static async Task<CaseOutcome> Rv13_4(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(128, 1341);
        var gp = c.As(Gp);
        var controlGrant = gp.PresignBoundPut(c.Bucket(Stg), c.NewKey("RV-13.4-control"), body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var control = CaseEvaluator.EvaluatePositive((await gp.SendGrantAsync(controlGrant, SendBody(body), ct)).Response, true);
        var parts = new List<CaseOutcome> { control };
        var mutations = new (GrantMutation Mutation, Func<string, string?> Value, HttpMethod? Method)[]
        {
            (GrantMutation.None, _ => null, HttpMethod.Delete),
            (GrantMutation.SwapKey, _ => c.NewKey("RV-13.4-swapped"), null),
            (GrantMutation.SwapBucketHost, _ => c.Bucket(Cln), null),
            (GrantMutation.AlterSignature, _ => null, null),
            (GrantMutation.AlterDate, _ => null, null),
            (GrantMutation.AlterExpires, _ => null, null),
            (GrantMutation.AlterSignedHeaders, _ => null, null),
        };
        foreach (var (mutation, value, method) in mutations)
        {
            var key = c.NewKey("RV-13.4");
            var grant = gp.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
            var mutationValue = value(key);
            var request = SendBody(body) with { Mutation = mutation, MutationValue = mutationValue, MethodOverride = method };
            var swappedBefore = mutation == GrantMutation.SwapKey ? await c.CountVersionsAsync(Stg, mutationValue!, ct) : 0;
            var outcome = await NegativeWithUnchangedCount(c, control, Stg, key, async () => (await gp.SendGrantAsync(grant, request, ct)).Response,
                Deny("any change to a signed element fails SigV4", SignatureMismatch), ct);
            if (mutation == GrantMutation.SwapKey && outcome.Status == CaseStatus.Passed
                && await c.CountVersionsAsync(Stg, mutationValue!, ct) is var swappedAfter && (swappedBefore is null || swappedAfter != swappedBefore))
            {
                outcome = swappedBefore is null || swappedAfter is null
                    ? CaseEvaluator.SideEffectUnavailable("swapped-key version count")
                    : new CaseOutcome(CaseStatus.Failed, "the tampered request stored an object under the swapped key");
            }

            parts.Add(outcome);
        }

        parts.Add(await DownloadGrantTampering(c, ct));
        return CaseEvaluator.Combine(parts);
    }

    // RV-13.4 (download half): an exact-version GET grant from dl, tampered in one signed element at a time. A
    // tampered grant must never return data, in particular never the bytes of another version or key.
    private static async Task<CaseOutcome> DownloadGrantTampering(CaseContext c, CancellationToken ct)
    {
        var (seed, version, key) = await SeedCleanAsync(c, "RV-13.4-dl", ct);
        var (otherSeed, otherVersion, otherKey) = await SeedCleanAsync(c, "RV-13.4-dl-other", ct);
        if (version is null || otherVersion is null)
        {
            return CaseEvaluator.Combine([seed, otherSeed]);
        }

        var dl = c.As(Dl);
        var get = new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null);
        var control = CaseEvaluator.EvaluatePositive((await dl.SendGrantAsync(dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(5), null, null), get, ct)).Response, true);
        var parts = new List<CaseOutcome> { control };
        var mutations = new (GrantMutation Mutation, string? Value, HttpMethod? Method)[]
        {
            (GrantMutation.SwapVersionId, otherVersion, null),
            (GrantMutation.RemoveVersionId, null, null),
            (GrantMutation.SwapKey, otherKey, null),
            (GrantMutation.AlterSignature, null, null),
            (GrantMutation.AlterDate, null, null),
            (GrantMutation.None, null, HttpMethod.Put),
        };
        foreach (var (mutation, value, method) in mutations)
        {
            var grant = dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(5), null, null);
            parts.Add(await NegativeWithUnchangedCount(c, control, Cln, key,
                async () => (await dl.SendGrantAsync(grant, get with { Mutation = mutation, MutationValue = value, MethodOverride = method }, ct)).Response,
                Deny("any change to a signed element of a GET grant fails SigV4", SignatureMismatch), ct));
        }

        return CaseEvaluator.Combine(parts);
    }

    // RV-13.5: swapping in an equally authorized signer's credential scope fails the signature (TMP-07).
    private static async Task<CaseOutcome> Rv13_5(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(128, 1351);
        var alt = c.As(UplAlt);
        var altGrant = alt.PresignBoundPut(c.Bucket(Stg), c.NewKey("RV-13.5-control"), body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var control = CaseEvaluator.EvaluatePositive((await alt.SendGrantAsync(altGrant, SendBody(body), ct)).Response, true);
        var key = c.NewKey("RV-13.5");
        var upl = c.As(Upl);
        var grant = upl.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var donor = alt.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var request = SendBody(body) with { Mutation = GrantMutation.SwapCredentialFromDonor, CredentialDonor = donor };
        return await NegativeWithUnchangedCount(c, control, Stg, key, async () => (await upl.SendGrantAsync(grant, request, ct)).Response,
            Deny("both signers are authorized, so only the signature can fail", SignatureMismatch), ct);
    }

    // RV-16: exact-version download grant honours attachment/no-store; nosniff is recorded as absent (R11); a plain
    // GET by dl (no s3:GetObject) is refused.
    private static async Task<CaseOutcome> Rv16(CaseContext c, CancellationToken ct)
    {
        var (seed, version, key) = await SeedCleanAsync(c, "RV-16", ct);
        if (version is null)
        {
            return seed;
        }

        var dl = c.As(Dl);
        var grant = dl.PresignVersionGet(c.Bucket(Cln), key, version, TimeSpan.FromMinutes(2), "attachment", "no-store");
        var response = await dl.SendGrantAsync(grant, new GrantRequest(GrantMutation.None, null, null, null, BodyMode.ContentLength, null), ct);
        var control = CaseEvaluator.EvaluatePositive(response.Response,
            response.ContentDisposition == "attachment" && response.CacheControl == "no-store" && response.VersionIdHeader == version);
        var combined = CaseEvaluator.Combine(
        [
            control,
            CaseEvaluator.EvaluateNegative(control, (await dl.GetLatestAsync(c.Bucket(Cln), key, ct)).Response,
                Deny("dl has no s3:GetObject, so an unversioned read is refused", AccessDenied), true),
        ]);

        // The nosniff observation (R11) is recorded in the reason, not as a pass/fail subcheck.
        return combined with { Reason = $"{combined.Reason}; X-Content-Type-Options present: {response.ContentTypeOptions is not null} (R11 observation)" };
    }

    // RV-18: unsigned extra headers on a bound PUT are refused. Repeated with a gp-signed grant so that an IAM
    // refusal (upl lacks s3:PutObjectTagging) is separated from signature binding.
    private static async Task<CaseOutcome> Rv18(CaseContext c, CancellationToken ct)
    {
        var body = Payloads.Synthetic(128, 1801);
        var control = await Rv13_4Control(c, body, ct);
        var extras = new Dictionary<string, string>[]
        {
            new() { ["x-amz-tagging"] = "docrelay-scan=clean" },
            new() { ["x-amz-storage-class"] = "STANDARD_IA" },
            new() { ["x-amz-website-redirect-location"] = "/elsewhere" },
            new() { ["x-amz-acl"] = "public-read" },
            new() { ["x-amz-meta-extra"] = "synthetic" },
            new() { ["x-amz-server-side-encryption-customer-algorithm"] = "AES256" },
        };
        var gpGrant = c.As(Gp).PresignBoundPut(c.Bucket(Stg), c.NewKey("RV-18-gp-control"), body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        var gpControl = CaseEvaluator.EvaluatePositive((await c.As(Gp).SendGrantAsync(gpGrant, SendBody(body), ct)).Response, true);
        var parts = new List<CaseOutcome> { control, gpControl };
        foreach (var signer in new[] { Upl, Gp })
        {
            foreach (var extra in extras)
            {
                var key = c.NewKey("RV-18");
                var port = c.As(signer);
                var grant = port.PresignBoundPut(c.Bucket(Stg), key, body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
                var headers = new Dictionary<string, string>(extra) { ["x-amz-checksum-sha256"] = Payloads.Sha256Base64(body) };
                var request = new GrantRequest(GrantMutation.None, null, null, body, BodyMode.ContentLength, headers);
                // Per-signer expectations: upl lacks s3:PutObjectTagging, so for upl an IAM refusal (AccessDenied) is
                // possible and is NOT signature evidence; gp has no tagging either, so only the non-tagging headers
                // isolate signature binding. The tagging header row is therefore accepted as AccessDenied for both.
                var tagging = extra.ContainsKey("x-amz-tagging");
                var expectation = signer == Upl || tagging
                    ? Deny("unsigned header refused; cause may be IAM (no tagging permission) or SigV4", SignatureMismatch, AccessDenied, (400, ErrorCodes.InvalidArgument), (400, ErrorCodes.InvalidRequest))
                    : Deny("gp-signed grant: only signature binding (or header validation) can refuse", SignatureMismatch, (400, ErrorCodes.InvalidArgument), (400, ErrorCodes.InvalidRequest));
                parts.Add(await NegativeWithUnchangedCount(c, signer == Upl ? control : gpControl, Stg, key, async () => (await port.SendGrantAsync(grant, request, ct)).Response, expectation, ct));
            }
        }

        return CaseEvaluator.Combine(parts);
    }

    private static async Task<CaseOutcome> Rv13_4Control(CaseContext c, byte[] body, CancellationToken ct)
    {
        var upl = c.As(Upl);
        var grant = upl.PresignBoundPut(c.Bucket(Stg), c.NewKey("RV-18-control"), body.LongLength, Payloads.Sha256Base64(body), TimeSpan.FromMinutes(5));
        return CaseEvaluator.EvaluatePositive((await upl.SendGrantAsync(grant, SendBody(body), ct)).Response, true);
    }
}
