using System.Net;
using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>
/// The approved AWS SDK clients (STS, IAM, KMS, tagging, Access Analyzer, S3 Control) exercised through a synthetic,
/// in-memory transport. These tests verify request construction, pagination, response checks and fail-closed
/// behaviour of the harness adapters; they are NOT evidence of real AWS behaviour.
/// </summary>
public sealed class AdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AWSCredentials SyntheticCreds = new BasicAWSCredentials("SYNTHETICKEYID", "synthetic-secret");

    private static CredentialSupplier Supplies(AWSCredentials? credentials) => _ => Task.FromResult(credentials);

    private static ControlPlane Unbudgeted => new(null, null);

    // ---------------- STS ----------------

    [Fact]
    public async Task GetCallerIdentity_reads_the_operator_identity_from_the_pinned_regional_endpoint()
    {
        var aws = new SyntheticControlPlane();

        var result = await new StsIdentityVerifier(SyntheticCreds, Unbudgeted, aws.Transport).GetCallerIdentityAsync(Ct);

        Assert.Equal(Synthetic.Account, result.Identity!.Account);
        Assert.Equal(aws.CallerArn, result.Identity.Arn);
        var request = Assert.Single(aws.Requests);
        Assert.Equal("https", request.Uri.Scheme);
        Assert.Equal("sts.eu-central-1.amazonaws.com", request.Uri.Host);
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=SYNTHETICKEYID/", request.Headers["authorization"], StringComparison.Ordinal);
        Assert.Contains("/eu-central-1/sts/aws4_request", request.Headers["authorization"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_identity_call_returns_a_sanitized_reason_and_no_identity()
    {
        var aws = new SyntheticControlPlane();
        aws.Failures["GetCallerIdentity"] = () => FakeAwsHandler.QueryError("AccessDenied");

        var result = await new StsIdentityVerifier(SyntheticCreds, Unbudgeted, aws.Transport).GetCallerIdentityAsync(Ct);

        Assert.Null(result.Identity);
        Assert.Contains("AccessDenied", result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("arn:", result.Reason, StringComparison.Ordinal);
    }

    private static StsRoleCredentialSource Roles(SyntheticControlPlane aws, ControlPlane? control = null) =>
        new(SyntheticCreds, aws.Manifest, Synthetic.RunId, control ?? Unbudgeted, aws.Transport, new FakeClock(DateTimeOffset.UtcNow));

    [Fact]
    public async Task AssumeRole_uses_only_the_manifest_role_a_named_short_session_and_the_session_policy()
    {
        var aws = new SyntheticControlPlane();
        const string policy = "{\"Version\":\"2012-10-17\",\"Statement\":[{\"Effect\":\"Allow\",\"Action\":\"s3:GetObjectVersion\",\"Resource\":\"*\"}]}";

        var session = await Roles(aws).AssumeAsync(RoleAlias.Kp, policy, TimeSpan.FromHours(1), Ct);

        Assert.False(session.IsBlocked, session.Reason);
        Assert.IsType<SessionAWSCredentials>(session.Credentials);
        Assert.NotNull(session.Expires);
        var request = Assert.Single(aws.Requests);
        Assert.Equal($"arn:aws:iam::{Synthetic.Account}:role/drtest/drtest-kms-probe", request.Form("RoleArn"));
        Assert.Equal($"drtest-{Synthetic.RunId}-kp", request.Form("RoleSessionName"));
        Assert.Equal("3600", request.Form("DurationSeconds"));
        Assert.Equal(policy, request.Form("Policy"));
    }

    [Fact]
    public async Task A_role_missing_from_the_manifest_is_blocked_without_any_request_and_never_replaced()
    {
        var aws = new SyntheticControlPlane(Synthetic.Manifest(m => m with { Roles = m.Roles.Where(r => r.Alias != "kp").ToList() }));

        var session = await Roles(aws).AssumeAsync(RoleAlias.Kp, null, TimeSpan.FromHours(1), Ct);

        Assert.True(session.IsBlocked);
        Assert.Empty(aws.Requests);
    }

    [Theory]
    [InlineData("{\"Version\":\"2012-10-17\",\"Statement\":[{\"Effect\":\"Deny\",\"Action\":\"*\",\"Resource\":\"*\"}]}")]
    [InlineData("not json")]
    [InlineData("{\"Version\":\"2008-10-17\",\"Statement\":[{\"Effect\":\"Allow\"}]}")]
    public async Task Invalid_session_policies_are_refused_before_any_request(string policy)
    {
        var aws = new SyntheticControlPlane();

        var session = await Roles(aws).AssumeAsync(RoleAlias.Kp, policy, TimeSpan.FromHours(1), Ct);

        Assert.True(session.IsBlocked);
        Assert.Empty(aws.Requests);
        Assert.NotNull(StsRoleCredentialSource.ValidateSessionPolicy(new string(' ', 2049)));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(61)]
    public async Task Session_durations_outside_15_to_60_minutes_are_refused(int minutes)
    {
        var aws = new SyntheticControlPlane();

        Assert.True((await Roles(aws).AssumeAsync(RoleAlias.Obs, null, TimeSpan.FromMinutes(minutes), Ct)).IsBlocked);
        Assert.Empty(aws.Requests);
    }

    [Fact]
    public async Task A_session_for_another_principal_or_with_a_too_long_expiry_is_refused()
    {
        var other = new SyntheticControlPlane { AssumedArnOverride = $"arn:aws:sts::{Synthetic.Account}:assumed-role/drtest-grant-probe/x" };
        var tooLong = new SyntheticControlPlane { SessionLifetime = TimeSpan.FromHours(12) };

        Assert.True((await Roles(other).AssumeAsync(RoleAlias.Obs, null, TimeSpan.FromHours(1), Ct)).IsBlocked);
        Assert.True((await Roles(tooLong).AssumeAsync(RoleAlias.Obs, null, TimeSpan.FromHours(1), Ct)).IsBlocked);
    }

    // ---------------- KMS (X-04) ----------------

    [Fact]
    public async Task Keys_are_verified_with_paginated_tags_rotation_and_policy_hash()
    {
        var aws = new SyntheticControlPlane();

        var result = await new KmsKeyInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyKeysAsync(aws.Manifest, Ct);

        Assert.True(result.Passed, result.Reason);
        Assert.All(aws.Requests, r => Assert.Equal("kms.eu-central-1.amazonaws.com", r.Uri.Host));
        Assert.Equal(aws.Manifest.Keys.Count * 2, aws.Requests.Count(r => r.Operation == "ListResourceTags"));
    }

    [Theory]
    [InlineData("rotation")]
    [InlineData("policy")]
    [InlineData("tag")]
    [InlineData("denied")]
    public async Task Any_key_deviation_fails_X04(string deviation)
    {
        var aws = new SyntheticControlPlane
        {
            RotationDisabled = deviation == "rotation", WrongKeyPolicy = deviation == "policy", KeyTagMissing = deviation == "tag",
        };
        if (deviation == "denied")
        {
            aws.Failures["DescribeKey"] = () => FakeAwsHandler.JsonError("AccessDeniedException");
        }

        var result = await new KmsKeyInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyKeysAsync(aws.Manifest, Ct);

        Assert.False(result.Passed);
        Assert.False(result.IsBlocked);
        Assert.DoesNotContain("arn:", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_observer_session_every_inspector_is_blocked_and_sends_nothing()
    {
        var aws = new SyntheticControlPlane();
        var none = Supplies(null);

        Assert.True((await new KmsKeyInspector(none, Unbudgeted, aws.Transport).VerifyKeysAsync(aws.Manifest, Ct)).IsBlocked);
        Assert.True((await new IamRoleInspector(none, Unbudgeted, aws.Transport).VerifyRolesAsync(aws.Manifest, Ct)).IsBlocked);
        Assert.True((await new TagInventoryInspector(none, Unbudgeted, aws.Transport).VerifyTaggedInventoryAsync(aws.Manifest, Ct)).IsBlocked);
        Assert.True((await new AccessAnalyzerInspector(none, Unbudgeted, aws.Transport).VerifyAnalyzerAsync(aws.Manifest, Ct)).IsBlocked);
        Assert.Null((await new S3ControlAccountPrivacyReader(none, Synthetic.Account, Unbudgeted, aws.Transport).ReadAccountPublicAccessBlockAsync(Ct)).AllFourEnabled);
        Assert.Empty(aws.Requests);
    }

    [Fact]
    public async Task Key_facts_report_rotation_and_account()
    {
        var aws = new SyntheticControlPlane();

        var (response, facts) = await new KmsKeyInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).ReadKeyAsync(aws.Manifest.Keys[0].Arn, Ct);

        Assert.Equal(ResponseKind.Success, response.Kind);
        Assert.Equal(new KeyFacts(true, true, true, true), facts);
    }

    // ---------------- IAM (X-06) ----------------

    [Fact]
    public async Task Roles_are_verified_against_the_manifest_from_the_global_iam_endpoint()
    {
        var aws = new SyntheticControlPlane();

        var result = await new IamRoleInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyRolesAsync(aws.Manifest, Ct);

        Assert.True(result.Passed, result.Reason);
        Assert.All(aws.Requests, r => Assert.Equal("iam.amazonaws.com", r.Uri.Host));
        Assert.Equal(aws.Manifest.Roles.Count, aws.Requests.Count(r => r.Operation == "ListRoles"));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("stop")]
    [InlineData("boundary")]
    public async Task Role_deviations_fail_X06(string deviation)
    {
        var aws = new SyntheticControlPlane { ExtraRole = deviation == "extra", StopAttached = deviation == "stop", BoundaryMissing = deviation == "boundary" };

        var result = await new IamRoleInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyRolesAsync(aws.Manifest, Ct);

        Assert.False(result.Passed);
        Assert.False(result.IsBlocked);
        Assert.Contains(deviation switch { "extra" => "unexpected", "stop" => "drtest-stop is attached", _ => "permissions boundary" }, result.Reason, StringComparison.Ordinal);
    }

    // ---------------- Tagging (X-05) ----------------

    [Fact]
    public async Task The_tag_inventory_is_paginated_and_must_equal_the_manifest()
    {
        var aws = new SyntheticControlPlane();

        var result = await new TagInventoryInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyTaggedInventoryAsync(aws.Manifest, Ct);

        Assert.True(result.Passed, result.Reason);
        Assert.Equal(aws.Manifest.Buckets.Count + aws.Manifest.Keys.Count, aws.Requests.Count);
        Assert.All(aws.Requests, r => Assert.Equal("tagging.eu-central-1.amazonaws.com", r.Uri.Host));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Missing_or_unexpected_tagged_resources_fail_X05(bool extra, bool missing)
    {
        var aws = new SyntheticControlPlane { ExtraTaggedResource = extra, MissingTaggedKey = missing };

        var result = await new TagInventoryInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyTaggedInventoryAsync(aws.Manifest, Ct);

        Assert.False(result.Passed);
    }

    // ---------------- Access Analyzer (X-07) ----------------

    [Fact]
    public async Task The_analyzer_must_be_active_fresh_and_free_of_findings_for_run_resources()
    {
        var aws = new SyntheticControlPlane();

        var result = await new AccessAnalyzerInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyAnalyzerAsync(aws.Manifest, Ct);

        Assert.True(result.Passed, result.Reason);
        Assert.All(aws.Requests, r => Assert.Equal("access-analyzer.eu-central-1.amazonaws.com", r.Uri.Host));
        Assert.Equal(2, aws.Requests.Count(r => r.Uri.AbsolutePath == "/finding"));
    }

    [Theory]
    [InlineData("creating")]
    [InlineData("stale")]
    [InlineData("finding")]
    public async Task Analyzer_deviations_fail_X07(string deviation)
    {
        var aws = new SyntheticControlPlane
        {
            AnalyzerStatus = deviation == "creating" ? "CREATING" : "ACTIVE", StaleAnalysis = deviation == "stale", ActiveFinding = deviation == "finding",
        };

        var result = await new AccessAnalyzerInspector(Supplies(SyntheticCreds), Unbudgeted, aws.Transport).VerifyAnalyzerAsync(aws.Manifest, Ct);

        Assert.False(result.Passed);
    }

    // ---------------- S3 Control (RV-01) ----------------

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task The_account_public_access_block_is_read_from_the_account_endpoint(bool partial, bool absent, bool expected)
    {
        var aws = new SyntheticControlPlane { AccountBpaPartial = partial, AccountBpaAbsent = absent };

        var (response, all) = await new S3ControlAccountPrivacyReader(Supplies(SyntheticCreds), Synthetic.Account, Unbudgeted, aws.Transport).ReadAccountPublicAccessBlockAsync(Ct);

        Assert.Equal(ResponseKind.Success, response.Kind);
        Assert.Equal(expected, all);
        var request = Assert.Single(aws.Requests);
        Assert.Equal($"{Synthetic.Account}.s3-control.eu-central-1.amazonaws.com", request.Uri.Host);
        Assert.Equal(Synthetic.Account, request.Headers["x-amz-account-id"]);
    }

    // ---------------- Control-plane accounting, stop and cancellation ----------------

    [Fact]
    public async Task Control_plane_requests_are_budgeted_journaled_and_kms_calls_count_as_kms()
    {
        var aws = new SyntheticControlPlane();
        var store = new InMemoryRunStore();
        var attempt = store.TryClaim(Synthetic.RunId, new string('f', 64), Synthetic.Now, out _)!;
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now), journal: attempt);
        var control = new ControlPlane(budget, new StopController(budget));

        await new KmsKeyInspector(Supplies(SyntheticCreds), control, aws.Transport).ReadKeyAsync(aws.Manifest.Keys[0].Arn, Ct);

        Assert.Equal((2L, 2L), (budget.Snapshot().ControlPlane, budget.Snapshot().EstimatedKms));
        Assert.Equal(2, store.Journal.Count(l => l.Contains(":ControlPlane:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task After_a_stop_no_control_plane_request_is_sent()
    {
        var aws = new SyntheticControlPlane();
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        stop.RequestStop();

        var identity = await new StsIdentityVerifier(SyntheticCreds, new ControlPlane(budget, stop), aws.Transport).GetCallerIdentityAsync(Ct);

        Assert.Null(identity.Identity);
        Assert.Empty(aws.Requests);
    }

    [Fact]
    public async Task Past_the_deadline_no_control_plane_request_is_sent()
    {
        var aws = new SyntheticControlPlane();
        var clock = new FakeClock(Synthetic.Now);
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima with { MaxRunMinutes = 60 }, clock);
        clock.Advance(TimeSpan.FromHours(2));

        var identity = await new StsIdentityVerifier(SyntheticCreds, new ControlPlane(budget, new StopController(budget)), aws.Transport).GetCallerIdentityAsync(Ct);

        Assert.Null(identity.Identity);
        Assert.Empty(aws.Requests);
    }

    [Fact]
    public async Task A_stop_cancels_an_in_flight_control_plane_request()
    {
        var aws = new SyntheticControlPlane();
        aws.Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);

        var pending = new StsIdentityVerifier(SyntheticCreds, new ControlPlane(budget, stop), aws.Transport).GetCallerIdentityAsync(Ct);
        await aws.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        stop.RequestStop();
        var identity = await pending.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Null(identity.Identity);
        Assert.Contains("Cancelled", identity.Reason, StringComparison.Ordinal);
        Assert.Equal(1, stop.InFlightAtStop);
        Assert.Equal(1, budget.Snapshot().ControlPlane);
    }

    [Fact]
    public async Task Malformed_provider_documents_are_unexpected_responses_never_successes()
    {
        var aws = new SyntheticControlPlane();
        aws.Failures["GetCallerIdentity"] = () => FakeAwsHandler.Xml("<not-closed", HttpStatusCode.OK);

        var identity = await new StsIdentityVerifier(SyntheticCreds, Unbudgeted, aws.Transport).GetCallerIdentityAsync(Ct);

        Assert.Null(identity.Identity);
    }

    [Fact]
    public void Offline_tests_never_configure_a_production_transport() =>
        Assert.Equal(0, AwsTransport.ProductionClients);

    // ---------------- Operator credentials (Identity Center) ----------------

    private static string ProfileFiles(string config, string credentials = "")
    {
        var dir = Directory.CreateTempSubdirectory("docrelay-profiles-").FullName;
        File.WriteAllText(Path.Combine(dir, "config"), config);
        File.WriteAllText(Path.Combine(dir, "credentials"), credentials);
        return Path.Combine(dir, "credentials");
    }

    private const string SsoProfile = """
        [profile docrelay-sandbox-runner]
        sso_session = drs
        sso_account_id = 000000000000
        sso_role_name = DrSandboxTestRunner
        region = eu-central-1

        [sso-session drs]
        sso_start_url = https://example.invalid/start
        sso_region = eu-central-1
        sso_registration_scopes = sso:account:access
        """;

    [Fact]
    public void An_identity_center_profile_resolves_to_sdk_sso_credentials_without_interactive_login()
    {
        var path = ProfileFiles(SsoProfile);
        try
        {
            var result = new OperatorCredentialResolver(new SyntheticProfileStoreLocation(path)).Resolve(Synthetic.Profile, Synthetic.Account);

            var sso = Assert.IsType<SSOAWSCredentials>(result.Credentials);
            Assert.False(sso.Options.SupportsGettingNewToken);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("account", "sso_account_id = 000000000000", "sso_account_id = 111111111111")]
    [InlineData("permission set", "sso_role_name = DrSandboxTestRunner", "sso_role_name = DrSandboxSetupAdmin")]
    [InlineData("region", "region = eu-central-1\n", "region = us-east-1\n")]
    [InlineData("sso region", "sso_region = eu-central-1", "sso_region = us-east-1")]
    [InlineData("process", "region = eu-central-1\n", "region = eu-central-1\ncredential_process = /bin/false\n")]
    [InlineData("role chaining", "region = eu-central-1\n", "region = eu-central-1\nrole_arn = arn:aws:iam::000000000000:role/x\nsource_profile = other\n")]
    [InlineData("missing", "[profile docrelay-sandbox-runner]", "[profile some-other-profile]")]
    public void Non_conforming_operator_profiles_are_refused(string label, string from, string to)
    {
        var path = ProfileFiles(SsoProfile.Replace(from, to, StringComparison.Ordinal));
        try
        {
            var result = new OperatorCredentialResolver(new SyntheticProfileStoreLocation(path)).Resolve(Synthetic.Profile, Synthetic.Account);

            Assert.True(result.Credentials is null, label);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void A_profile_with_static_keys_is_refused()
    {
        var path = ProfileFiles(SsoProfile, "[docrelay-sandbox-runner]\naws_access_key_id = SYNTHETICKEYID\naws_secret_access_key = synthetic\n");
        try
        {
            Assert.Null(new OperatorCredentialResolver(new SyntheticProfileStoreLocation(path)).Resolve(Synthetic.Profile, Synthetic.Account).Credentials);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
