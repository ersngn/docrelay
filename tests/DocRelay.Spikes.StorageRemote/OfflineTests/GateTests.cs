using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Security;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>H-01..H-05 offline gate. Synthetic environment and files only; nothing real is read.</summary>
public sealed class GateTests
{
    private static GateDecision Evaluate(FakeEnvironment env, FakeFiles files, DateTimeOffset? now = null) =>
        new RemoteExecutionGate(env, files, new FakeClock(now ?? Synthetic.Now)).Evaluate();

    [Fact]
    public void Without_any_opt_in_the_gate_is_not_opted_in_and_reads_no_file()
    {
        var env = new FakeEnvironment();
        var files = new FakeFiles();

        var decision = Evaluate(env, files);

        Assert.Equal(GateState.NotOptedIn, decision.State);
        Assert.Equal(0, files.ReadCount);
        Assert.All(env.Reads, name => Assert.StartsWith("DOCRELAY_REMOTE_", name, StringComparison.Ordinal));
    }

    [Fact]
    public void A_complete_valid_opt_in_opens_the_gate_with_a_manifest_hash()
    {
        var (env, files) = Synthetic.OptIn();

        var decision = Evaluate(env, files);

        Assert.True(decision.State == GateState.Open, string.Join("; ", decision.Reasons));
        Assert.Matches("^[0-9a-f]{64}$", decision.ManifestSha256);
    }

    [Theory]
    [InlineData(HarnessConstants.ModeVariable)]
    [InlineData(HarnessConstants.RunConfigVariable)]
    [InlineData(HarnessConstants.InvocationVariable)]
    public void Any_single_missing_opt_in_variable_fails_closed(string removed)
    {
        var (env, files) = Synthetic.OptIn();
        env.Values.Remove(removed);

        Assert.Equal(GateState.Invalid, Evaluate(env, files).State);
    }

    [Theory]
    [InlineData(HarnessConstants.ModeVariable, HarnessConstants.ModeValue)]
    [InlineData(HarnessConstants.RunConfigVariable, Synthetic.ConfigPath)]
    [InlineData(HarnessConstants.InvocationVariable, Synthetic.RunId)]
    public void No_single_variable_is_sufficient(string name, string value)
    {
        var (_, files) = Synthetic.OptIn();
        var env = new FakeEnvironment(new Dictionary<string, string> { [name] = value });

        Assert.Equal(GateState.Invalid, Evaluate(env, files).State);
    }

    [Fact]
    public void An_unsupported_mode_value_fails_closed()
    {
        var (env, files) = Synthetic.OptIn();
        env.Values[HarnessConstants.ModeVariable] = "phase2-execute";

        Assert.Equal(GateState.Invalid, Evaluate(env, files).State);
    }

    [Fact]
    public void The_invocation_token_must_equal_the_run_id()
    {
        var (env, files) = Synthetic.OptIn();
        env.Values[HarnessConstants.InvocationVariable] = "d01-20270115-ffff";

        var decision = Evaluate(env, files);

        Assert.Equal(GateState.Invalid, decision.State);
        Assert.Contains(decision.Reasons, r => r.Contains(HarnessConstants.InvocationVariable, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("GITHUB_ACTIONS", "true")]
    [InlineData("AWS_ACCESS_KEY_ID", "AK" + "IASYNTHETICEXAMPLE")]
    [InlineData("AWS_SECRET_ACCESS_KEY", "synthetic-secret-value")]
    [InlineData("AWS_SESSION_TOKEN", "synthetic-session-token")]
    [InlineData("AWS_ENDPOINT_URL", "http://127.0.0.1:8333")]
    [InlineData("AWS_ENDPOINT_URL_S3", "https://seaweedfs.local")]
    [InlineData("AWS_CA_BUNDLE", "/tmp/ca.pem")]
    [InlineData("HTTPS_PROXY", "http://proxy.local:3128")]
    [InlineData("AWS_CONFIG_FILE", "/tmp/other-config")]
    [InlineData("AWS_SHARED_CREDENTIALS_FILE", "/tmp/other-credentials")]
    [InlineData("AWS_CONTAINER_CREDENTIALS_FULL_URI", "http://169.254.170.2/creds")]
    [InlineData("AWS_WEB_IDENTITY_TOKEN_FILE", "/tmp/token")]
    [InlineData("AWS_PROFILE", "some-other-profile")]
    [InlineData("AWS_REGION", "us-east-1")]
    public void Unsafe_environment_fails_closed_without_echoing_values(string name, string value)
    {
        var (env, files) = Synthetic.OptIn();
        env.Values[name] = value;

        var decision = Evaluate(env, files);

        Assert.Equal(GateState.Invalid, decision.State);
        Assert.DoesNotContain(decision.Reasons, r => r.Contains(value, StringComparison.Ordinal));
    }

    [Fact]
    public void The_approved_profile_and_pinned_region_are_accepted()
    {
        var (env, files) = Synthetic.OptIn();
        env.Values["AWS_PROFILE"] = Synthetic.Profile;
        env.Values["AWS_REGION"] = HarnessConstants.Region;

        Assert.Equal(GateState.Open, Evaluate(env, files).State);
    }

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public void Invalid_run_configurations_fail_closed(string label, RemoteRunConfiguration config)
    {
        var (env, files) = Synthetic.OptIn(config);

        Assert.True(Evaluate(env, files).State == GateState.Invalid, label);
    }

    public static TheoryData<string, RemoteRunConfiguration> InvalidConfigurations() => new()
    {
        { "run id format", Synthetic.Config(c => c with { RunId = "run-1" }) },
        { "account format", Synthetic.Config(c => c with { ExpectedAccountId = "12345" }) },
        { "region", Synthetic.Config(c => c with { Region = "us-east-1" }) },
        { "phase", Synthetic.Config(c => c with { Phase = "phase-2" }) },
        { "authorization reference", Synthetic.Config(c => c with { AuthorizationReference = "" }) },
        { "empty scope", Synthetic.Config(c => c with { CaseScope = [] }) },
        { "duplicate scope", Synthetic.Config(c => c with { CaseScope = ["RV-01", "RV-01"] }) },
        { "limits above maxima", Synthetic.Config(c => c with { Limits = c.Limits with { MaxStoredObjects = 201 } }) },
        { "non-positive limit", Synthetic.Config(c => c with { Limits = c.Limits with { MaxGetClassRequests = 0 } }) },
        { "schema version", Synthetic.Config(c => c with { SchemaVersion = 1 }) },
    };

    [Fact]
    public void Unknown_json_members_and_duplicate_properties_are_rejected()
    {
        var (env, files) = Synthetic.OptIn();
        files.Content[Synthetic.ConfigPath] = files.Content[Synthetic.ConfigPath].Replace("{", "{\"unexpected\":1,", StringComparison.Ordinal);
        Assert.Equal(GateState.Invalid, Evaluate(env, files).State);

        (env, files) = Synthetic.OptIn();
        files.Content[Synthetic.ConfigPath] = files.Content[Synthetic.ConfigPath].Replace("{", $"{{\"runId\":\"{Synthetic.RunId}\",", StringComparison.Ordinal);
        Assert.Equal(GateState.Invalid, Evaluate(env, files).State);
    }

    [Theory]
    [MemberData(nameof(InvalidManifests))]
    public void Invalid_manifests_fail_closed(string label, ResourceManifest manifest)
    {
        var (env, files) = Synthetic.OptIn(manifest: manifest);

        var decision = Evaluate(env, files);

        Assert.True(decision.State == GateState.Invalid, label);
        Assert.DoesNotContain(decision.Reasons, r => r.Contains(Synthetic.Account, StringComparison.Ordinal));
    }

    public static TheoryData<string, ResourceManifest> InvalidManifests()
    {
        var data = new TheoryData<string, ResourceManifest>
        {
            { "wrong account", Synthetic.Manifest(m => m with { AccountId = "111111111111" }) },
            { "wrong region", Synthetic.Manifest(m => m with { Region = "eu-west-1" }) },
            { "run id mismatch", Synthetic.Manifest(m => m with { RunId = "d01-20270115-cdef" }) },
            { "schema", Synthetic.Manifest(m => m with { SchemaVersion = 9 }) },
            { "window expired", Synthetic.Manifest(m => m with { Window = new ManifestWindow(Synthetic.Now.AddHours(-30), Synthetic.Now.AddMinutes(-1)) }) },
            { "window too long", Synthetic.Manifest(m => m with { Window = new ManifestWindow(Synthetic.Now.AddHours(-1), Synthetic.Now.AddHours(48)) }) },
            { "analyzer pending", Synthetic.Manifest(m => m with { Governance = m.Governance with { AnalyzerStatus = "CREATING" } }) },
            { "findings present", Synthetic.Manifest(m => m with { Governance = m.Governance with { ActiveExternalFindings = 1 } }) },
            { "not all analyzed", Synthetic.Manifest(m => m with { Governance = m.Governance with { AllRunResourcesAnalyzed = false } }) },
            { "stale governance", Synthetic.Manifest(m => m with { Governance = m.Governance with { AnalyzedAt = Synthetic.Now.AddHours(-3) } }) },
            { "missing bucket", Synthetic.Manifest(m => m with { Buckets = m.Buckets.Where(b => b.LogicalName != "EXP").ToList() }) },
            { "unexpected bucket", Synthetic.Manifest(m => m with { Buckets = [.. m.Buckets, m.Buckets[0] with { LogicalName = "PROBE" }] }) },
            { "duplicate bucket", Synthetic.Manifest(m => m with { Buckets = [.. m.Buckets, m.Buckets[1]] }) },
            { "bucket outside run", Synthetic.Manifest(m => m with { Buckets = [m.Buckets[0] with { Name = "production-docs" }, .. m.Buckets.Skip(1)] }) },
            { "bucket wrong key", Synthetic.Manifest(m => m with { Buckets = [m.Buckets[0] with { KmsKeyLogicalName = "K-CLN" }, .. m.Buckets.Skip(1)] }) },
            { "wrong tag", Synthetic.Manifest(m => m with { Buckets = [m.Buckets[0] with { Tags = new Dictionary<string, string>() }, .. m.Buckets.Skip(1)] }) },
            { "cors on clean", Synthetic.Manifest(m => m with { Buckets = [m.Buckets[0], m.Buckets[1] with { ConfigurationHashes = m.Buckets[1].ConfigurationHashes with { Cors = new string('b', 64) } }, m.Buckets[2]] }) },
            { "bad hash", Synthetic.Manifest(m => m with { Buckets = [m.Buckets[0] with { ConfigurationHashes = m.Buckets[0].ConfigurationHashes with { Policy = "nothex" } }, .. m.Buckets.Skip(1)] }) },
            { "key other account", Synthetic.Manifest(m => m with { Keys = [m.Keys[0] with { Arn = "arn:aws:kms:eu-central-1:111111111111:key/00000000-0000-4000-8000-000000000001" }, .. m.Keys.Skip(1)] }) },
            { "key other region", Synthetic.Manifest(m => m with { Keys = [m.Keys[0] with { Arn = m.Keys[0].Arn.Replace("eu-central-1", "us-east-1", StringComparison.Ordinal) }, .. m.Keys.Skip(1)] }) },
            { "missing decoy key", Synthetic.Manifest(m => m with { Keys = m.Keys.Where(k => k.LogicalName != "K-DEC").ToList() }) },
            { "role missing", Synthetic.Manifest(m => m with { Roles = m.Roles.Skip(1).ToList() }) },
            { "role outside path", Synthetic.Manifest(m => m with { Roles = [m.Roles[0] with { Arn = $"arn:aws:iam::{Synthetic.Account}:role/admin" }, .. m.Roles.Skip(1)] }) },
            { "role missing boundary", Synthetic.Manifest(m => m with { Roles = [m.Roles[0] with { PermissionsBoundaryName = "none" }, .. m.Roles.Skip(1)] }) },
            { "role without policies", Synthetic.Manifest(m => m with { Roles = [m.Roles[0] with { AttachedPolicyHashes = [] }, .. m.Roles.Skip(1)] }) },
            { "scope outside authorization", Synthetic.Manifest(m => m with { AuthorizedCaseIds = ["RV-01"] }) },
            { "manifest limits above maxima", Synthetic.Manifest(m => m with { Limits = m.Limits with { MaxProbeObjects = 11 } }) },
            { "authorization reference mismatch", Synthetic.Manifest(m => m with { AuthorizationReference = "OTHER-AUTH" }) },
        };
        return data;
    }

    [Fact]
    public void Config_limits_above_the_manifest_limits_fail_closed()
    {
        var manifest = Synthetic.Manifest(m => m with { Limits = m.Limits with { MaxPutClassRequests = 100 } });
        var (env, files) = Synthetic.OptIn(manifest: manifest);

        Assert.Equal(GateState.Invalid, Evaluate(env, files).State);
    }

    [Theory]
    [InlineData("http://s3.eu-central-1.amazonaws.com")]
    [InlineData("https://127.0.0.1:8333")]
    [InlineData("https://localhost")]
    [InlineData("https://10.0.0.5")]
    [InlineData("https://192.168.1.10")]
    [InlineData("https://seaweedfs.example.com")]
    [InlineData("https://s3.eu-central-1.amazonaws.com")]
    public void Every_explicit_endpoint_override_is_rejected(string endpoint) =>
        Assert.NotEmpty(TargetValidator.CheckEndpointOverride(new Uri(endpoint)));

    [Fact]
    public void No_endpoint_override_is_the_only_accepted_configuration() =>
        Assert.Empty(TargetValidator.CheckEndpointOverride(null));

    [Theory]
    [InlineData("https://bucket.s3.eu-central-1.amazonaws.com/key", true)]
    [InlineData("https://s3.eu-central-1.amazonaws.com/bucket/key", true)]
    [InlineData("http://bucket.s3.eu-central-1.amazonaws.com/key", false)]
    [InlineData("https://bucket.s3.us-east-1.amazonaws.com/key", false)]
    [InlineData("https://bucket.s3.eu-central-1.amazonaws.com.evil.example/key", false)]
    [InlineData("https://127.0.0.1/key", false)]
    [InlineData("https://bucket.s3.eu-central-1.amazonaws.com:8443/key", false)]
    public void Request_urls_must_be_https_aws_s3_in_the_pinned_region(string url, bool allowed) =>
        Assert.Equal(allowed, TargetValidator.IsAllowedS3RequestUri(new Uri(url)));

    [Fact]
    public async Task Client_factory_refuses_to_create_clients_unless_the_gate_is_open()
    {
        var notOpen = new GateDecision(GateState.NotOptedIn, ["no opt-in"]);
        var factory = new AwsRoleClientFactory(notOpen, new BlockedRoleCredentialSource());

        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateAsync(RoleAlias.Upl, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, AwsTransport.ProductionClients);
    }

    [Fact]
    public async Task Without_an_operator_session_an_open_gate_constructs_no_aws_client()
    {
        var (env, files) = Synthetic.OptIn();
        var gate = Evaluate(env, files);
        var factory = new AwsRoleClientFactory(gate, new BlockedRoleCredentialSource());

        var (port, reason) = await factory.CreateAsync(RoleAlias.Upl, null, TestContext.Current.CancellationToken);

        Assert.Null(port);
        Assert.StartsWith("BLOCKED", reason, StringComparison.Ordinal);
        Assert.Equal(0, AwsTransport.ProductionClients);
    }
}

/// <summary>The committed example files are synthetic and pass strict parsing and validation.</summary>
public sealed class ExampleFixtureTests
{
    [Fact]
    public void The_synthetic_example_manifest_and_run_configuration_validate()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var files = new FakeFiles();
        files.Content[Synthetic.ConfigPath] = File.ReadAllText(Path.Combine(fixtures, "example-run-config.synthetic.json"))
            .Replace("/path/on/operator/workstation/manifest.json", Synthetic.ManifestPath, StringComparison.Ordinal);
        var manifestText = File.ReadAllText(Path.Combine(fixtures, "example-manifest.synthetic.json"));
        files.Content[Synthetic.ManifestPath] = manifestText;
        files.Content[Synthetic.ConfigPath] = files.Content[Synthetic.ConfigPath].Replace(
            "/path/on/operator/workstation/runs/d01-20270115-ab12/operator-evidence.json", Synthetic.OperatorEvidencePath, StringComparison.Ordinal);
        // The operator fills in the approved manifest's hash; the example is a template with a placeholder.
        files.Content[Synthetic.OperatorEvidencePath] = File.ReadAllText(Path.Combine(fixtures, "example-operator-evidence.synthetic.json"))
            .Replace("REPLACE_WITH_THE_APPROVED_MANIFEST_SHA256", Manifest.CanonicalJson.Sha256Hex(manifestText), StringComparison.Ordinal);
        var env = new FakeEnvironment(new Dictionary<string, string>
        {
            [HarnessConstants.ModeVariable] = HarnessConstants.ModeValue,
            [HarnessConstants.RunConfigVariable] = Synthetic.ConfigPath,
            [HarnessConstants.InvocationVariable] = Synthetic.RunId,
        });

        var decision = new RemoteExecutionGate(env, files, new FakeClock(Synthetic.Now)).Evaluate();

        Assert.True(decision.State == GateState.Open, string.Join("; ", decision.Reasons));
        Assert.Equal(Synthetic.Account, decision.Manifest!.AccountId);
    }
}
