using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>Regression tests for the SDK integration and harness completion round (offline; no AWS request).</summary>
public sealed class SdkIntegrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------------- Dependency graph (section 5) ----------------

    [Fact]
    public void The_merged_dependency_graph_is_acyclic_known_ordered_and_category_A_only() =>
        Assert.Empty(RunScope.ValidateGraph());

    [Fact]
    public void The_RV_05_4_and_RV_26_cycle_is_resolved_and_RV_05_4_still_depends_on_RV_26()
    {
        Assert.Empty(ContractCaseRegistry.Dependencies("RV-26"));
        Assert.Contains("RV-26", ContractCaseRegistry.Dependencies("RV-05.4"));
        Assert.True(RunScope.PlanPosition("RV-26") < RunScope.PlanPosition("RV-05.4"));
    }

    [Fact]
    public void A_cycle_an_unknown_prerequisite_a_late_prerequisite_and_a_foreign_category_are_all_detected()
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>
        {
            ["RV-05.4"] = ["RV-26"],
            ["RV-26"] = ["RV-05.4"],
            ["RV-02.2"] = ["RV-99"],
            ["RV-01"] = ["RV-29"],
            ["RV-02.3"] = ["RV-03.2"],
        };

        var problems = RunScope.ValidateGraph(id => graph.TryGetValue(id, out var d) ? d : []);

        Assert.Contains(problems, p => p.StartsWith("dependency cycle:", StringComparison.Ordinal));
        Assert.Contains("RV-02.2 depends on unknown case RV-99", problems);
        Assert.Contains("RV-01 is scheduled before its prerequisite RV-29", problems);
        Assert.Contains("RV-02.3 (Category A) depends on non-Category-A case RV-03.2", problems);
    }

    [Theory]
    [InlineData(CaseStatus.Passed, "RV-02.1", true)]
    [InlineData(CaseStatus.Incomplete, "RV-02.1", false)]
    [InlineData(CaseStatus.Inconclusive, "RV-02.1", false)]
    [InlineData(CaseStatus.Blocked, "RV-02.1", false)]
    [InlineData(CaseStatus.NotTested, "RV-02.1", false)]
    [InlineData(CaseStatus.DeniedCauseUnproven, "RV-02.1", false)]
    [InlineData(CaseStatus.Failed, "RV-02.1", false)]
    [InlineData(CaseStatus.CharacterizedLimitation, "RV-02.1", false)]
    [InlineData(CaseStatus.CharacterizedLimitation, "RV-24b", true)]
    public void Only_an_actual_established_outcome_satisfies_a_prerequisite(CaseStatus status, string id, bool expected) =>
        Assert.Equal(expected, RunScope.Establishes(id, status));

    private static (RemoteRunCoordinator Coordinator, FakeS3World World) Coordinator(Func<string, ImplementationStatus>? statusOf = null, FakeS3World? world = null)
    {
        world ??= new FakeS3World
        {
            Allow = (role, op, _) => (role, op) switch
            {
                (RoleAlias.Upl, "PutObject") => true,
                (RoleAlias.Sv, "GetObjectVersion") => true,
                (RoleAlias.Obs, "ListBucketVersions" or "ListBucket") => true,
                _ => false,
            },
        };
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var ports = RoleAliases.All.ToDictionary(r => r, r => (IS3Port)new BudgetedS3Port(world.Port(r), budget, stop));
        var context = new CaseContext(Synthetic.RunId, Synthetic.Manifest(), ports, new FakeClock(Synthetic.Now), (_, _) => Task.CompletedTask);
        var template = new EvidenceRecord(Synthetic.RunId, "RV-01", "abcdef0", "phase-1", "harness", "x", CaseStatus.NotTested, EvidenceClass.NotTested,
            null, null, DenyDetail.None, "x", null, null, 0, 0, 0, 0, 0, new string('0', 64), "", FromRealProvider: false);
        return (new RemoteRunCoordinator(context, stop, new EvidenceWriter(new StringWriter()), id => template with { CaseId = id }, false, statusOf), world);
    }

    [Fact]
    public async Task A_dependent_case_does_not_run_after_a_prerequisite_that_was_only_partially_established()
    {
        var (coordinator, world) = Coordinator(id => id == "RV-02.1" ? ImplementationStatus.ImplementedPartialRemoteNotRun : ContractCaseRegistry.Get(id).Implementation);

        var runs = await coordinator.RunAsync(["RV-02.1", "RV-02.2"], Ct);

        Assert.Equal(CaseStatus.Incomplete, runs[0].Outcome.Status);
        Assert.Equal(CaseStatus.NotTested, runs[1].Outcome.Status);
        Assert.Equal("prerequisite RV-02.1 was not established (Incomplete)", runs[1].Outcome.Reason);
    }

    [Fact]
    public async Task A_dependent_case_does_not_run_after_a_failed_non_decisive_prerequisite_even_though_the_run_continues()
    {
        // sv may not read: RV-04.1 (mechanism-specific, "record" rule) fails, the run continues, but RV-04.4, which
        // depends on RV-04.1, is not run.
        var (coordinator, _) = Coordinator(world: new FakeS3World { Allow = (role, op, _) => (role, op) is (RoleAlias.Upl, "PutObject") or (RoleAlias.Obs, "ListBucketVersions" or "ListBucket") });

        var runs = await coordinator.RunAsync(["RV-04.1", "RV-04.4"], Ct);

        Assert.NotEqual(CaseStatus.Passed, runs[0].Outcome.Status);
        Assert.Equal(CaseStatus.NotTested, runs[1].Outcome.Status);
        Assert.StartsWith("prerequisite RV-04.1 was not established", runs[1].Outcome.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cases_that_need_a_narrowed_session_are_blocked_when_none_can_be_created()
    {
        var (coordinator, _) = Coordinator();

        var runs = await coordinator.RunAsync(["RV-08"], Ct);

        Assert.Equal(CaseStatus.Blocked, runs.Single().Outcome.Status);
    }

    // ---------------- Run identity (section 9) ----------------

    [Fact]
    public void A_symbolic_link_alias_of_the_run_directory_reaches_the_same_claim()
    {
        var root = Directory.CreateTempSubdirectory("docrelay-alias-").FullName;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            var alias = Path.Combine(root, "alias");
            Directory.CreateSymbolicLink(alias, real);

            using var first = new FileRunStore(real).TryClaim(Synthetic.RunId, new string('a', 64), Synthetic.Now, out _);
            var second = new FileRunStore(Path.Combine(alias, ".", "")).TryClaim(Synthetic.RunId, new string('a', 64), Synthetic.Now, out var reason);

            Assert.NotNull(first);
            Assert.Null(second);
            Assert.Equal(FileRunStore.Canonicalize(real), FileRunStore.Canonicalize(alias));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("relative/runs")]
    [InlineData("/operator/runs/../elsewhere")]
    [InlineData("")]
    public void The_run_directory_must_be_explicit_and_absolute(string directory) =>
        Assert.Contains("runDirectory must be an absolute path without relative segments",
            RunConfigurationValidator.Validate(Synthetic.Config(c => c with { RunDirectory = directory })));

    private static string Reserve(long seq, string cls = "PutClass", long objects = 1, long bytes = 10, long down = 0) =>
        $"{{\"Sequence\":{seq},\"Kind\":\"reserve\",\"Class\":\"{cls}\",\"UploadBytes\":{bytes},\"MaxDownloadBytes\":{down},\"StoredObjects\":{objects},\"StoredBytes\":{bytes},\"EstimatedKms\":1,\"StopProbe\":false,\"Reason\":null}}";

    private static string Adjust(long seq, string kind, long objects = 0, long bytes = 0, long down = 0) =>
        $"{{\"Sequence\":{seq},\"Kind\":\"{kind}\",\"Class\":\"-\",\"UploadBytes\":0,\"MaxDownloadBytes\":{down},\"StoredObjects\":{objects},\"StoredBytes\":{bytes},\"EstimatedKms\":0,\"StopProbe\":false,\"Reason\":null}}";

    public static TheoryData<string, string[]> CorruptJournals() => new()
    {
        { "duplicate sequence", [Reserve(1), Reserve(1)] },
        { "out of order", [Reserve(2), Reserve(1)] },
        { "unknown reservation", [Reserve(1), Adjust(9, "storage-released", 1, 10)] },
        { "double refund", [Reserve(1), Adjust(1, "not-dispatched"), Adjust(1, "not-dispatched")] },
        { "release after refund", [Reserve(1), Adjust(1, "not-dispatched"), Adjust(1, "storage-released", 1, 10)] },
        { "refund after release", [Reserve(1), Adjust(1, "storage-released", 1, 10), Adjust(1, "not-dispatched")] },
        { "release more than reserved", [Reserve(1), Adjust(1, "storage-released", 2, 10)] },
        { "settle more than reserved", [Reserve(1, "GetClass", 0, 0, 5), Adjust(1, "download-settled", down: 6)] },
        { "negative amount", [Reserve(1, objects: -1)] },
        { "overflow", [Reserve(1, bytes: long.MaxValue), Reserve(2, bytes: long.MaxValue)] },
        { "corrupt middle", [Reserve(1), "{\"Sequ", Reserve(2)] },
    };

    [Theory]
    [MemberData(nameof(CorruptJournals))]
    public void Unreconcilable_journals_require_manual_reconciliation(string label, string[] lines)
    {
        var error = Assert.Throws<InvalidDataException>(() => JournalReader.Totals(lines));
        Assert.Contains("manual reconciliation required", error.Message, StringComparison.Ordinal);
        Assert.NotNull(label);
    }

    [Fact]
    public void A_consistent_journal_reconciles_including_control_plane_requests()
    {
        var totals = JournalReader.Totals([Reserve(1), Reserve(2, "ControlPlane", 0, 0), Adjust(1, "storage-released", 1, 10), "{\"Sequence\":3,\"Ki"]);

        Assert.Equal((3L, 2L, 1L, 0L, true), (totals.Reservations, totals.PutClass, totals.ControlPlane, totals.StoredObjects, totals.TruncatedTail));
    }

    // ---------------- Sessions ----------------

    private static GateDecision OpenGate()
    {
        var (env, files) = Synthetic.OptIn();
        return new RemoteExecutionGate(env, files, new FakeClock(Synthetic.Now)).Evaluate();
    }

    [Fact]
    public async Task Role_sessions_are_reused_while_fresh_and_replaced_after_40_minutes()
    {
        var aws = new SyntheticControlPlane { Now = Synthetic.Now };
        var clock = new FakeClock(Synthetic.Now);
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, clock);
        var stop = new StopController(budget);
        var source = new StsRoleCredentialSource(new BasicAWSCredentials("SYNTHETICKEYID", "s"), aws.Manifest, Synthetic.RunId, new ControlPlane(budget, stop), aws.Transport, clock);
        using var pool = new RoleSessionPool(new AwsRoleClientFactory(OpenGate(), source, aws.Transport), budget, stop, clock);

        var (first, _) = await pool.GetAsync(RoleAlias.Sv, Ct);
        clock.Advance(TimeSpan.FromMinutes(39));
        var (same, _) = await pool.GetAsync(RoleAlias.Sv, Ct);
        clock.Advance(TimeSpan.FromMinutes(2));
        aws.Now = clock.UtcNow;
        var (renewed, _) = await pool.GetAsync(RoleAlias.Sv, Ct);

        Assert.Same(first, same);
        Assert.NotSame(first, renewed);
        Assert.Equal(2, aws.Requests.Count(r => r.Operation == "AssumeRole"));
        Assert.Equal(0, AwsTransport.ProductionClients);
    }

    [Fact]
    public async Task A_role_whose_session_cannot_be_renewed_is_removed_never_replaced_by_another()
    {
        var aws = new SyntheticControlPlane { Now = Synthetic.Now };
        var clock = new FakeClock(Synthetic.Now);
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, clock);
        var stop = new StopController(budget);
        var source = new StsRoleCredentialSource(new BasicAWSCredentials("SYNTHETICKEYID", "s"), aws.Manifest, Synthetic.RunId, new ControlPlane(budget, stop), aws.Transport, clock);
        using var pool = new RoleSessionPool(new AwsRoleClientFactory(OpenGate(), source, aws.Transport), budget, stop, clock);
        await pool.GetAsync(RoleAlias.Sv, Ct);
        aws.Failures["AssumeRole"] = () => FakeAwsHandler.QueryError("AccessDenied");
        clock.Advance(TimeSpan.FromMinutes(41));

        var (port, _) = await pool.GetAsync(RoleAlias.Sv, Ct);

        Assert.Null(port);
        Assert.False(pool.Ports.ContainsKey(RoleAlias.Sv));
    }

    [Fact]
    public async Task The_observer_credentials_are_cached_and_reassumed_when_less_than_20_minutes_remain()
    {
        var aws = new SyntheticControlPlane { Now = Synthetic.Now };
        var clock = new FakeClock(Synthetic.Now);
        var source = new StsRoleCredentialSource(new BasicAWSCredentials("SYNTHETICKEYID", "s"), aws.Manifest, Synthetic.RunId, new ControlPlane(null, null), aws.Transport, clock);
        var cache = new CachedRoleCredentials(source, RoleAlias.Obs, clock);

        var first = await cache.GetAsync(Ct);
        clock.Advance(TimeSpan.FromMinutes(30));
        var second = await cache.GetAsync(Ct);
        clock.Advance(TimeSpan.FromMinutes(11));
        aws.Now = clock.UtcNow;
        var third = await cache.GetAsync(Ct);

        Assert.Same(first, second);
        Assert.NotSame(second, third);
        Assert.Equal(2, aws.Requests.Count(r => r.Operation == "AssumeRole"));
    }

    // ---------------- Stop coverage of credential initialization ----------------

    /// <summary>Test-only credentials whose resolution never completes until cancelled.</summary>
    private sealed class HangingCredentials : AWSCredentials
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ImmutableCredentials GetCredentials() => throw new NotSupportedException();

        public override async Task<ImmutableCredentials> GetCredentialsAsync()
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task An_operator_stop_during_credential_initialization_cancels_it_and_no_identity_request_is_sent()
    {
        var runDirectory = Directory.CreateTempSubdirectory("docrelay-run-").FullName;
        try
        {
            var (env, files) = Synthetic.OptIn();
            var aws = new SyntheticControlPlane { Now = Synthetic.Now };
            var hanging = new HangingCredentials();
            var adapters = new AdapterEnvironment(aws.Transport, (_, _) => new OperatorCredentialResult(hanging, "synthetic"), OperatorCredentialsControlled: true);

            var run = RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", new InMemoryRunStore(), Ct,
                runDirectory, adapters, _ => ImplementationStatus.ImplementedRemoteNotRun);
            await hanging.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await File.WriteAllTextAsync(Path.Combine(runDirectory, "STOP"), "", Ct);
            var report = await run.WaitAsync(TimeSpan.FromSeconds(20), Ct);

            Assert.Equal(GateResult.Blocked, report.Preflight!.Gates.Single(g => g.Id == "X-01").Result);
            Assert.Contains("Cancelled", report.Preflight.Gates.Single(g => g.Id == "X-01").Reason, StringComparison.Ordinal);
            Assert.Empty(aws.Requests);
        }
        finally
        {
            Directory.Delete(runDirectory, recursive: true);
        }
    }

    // ---------------- Session policies ----------------

    [Fact]
    public void Harness_session_policies_are_valid_allow_only_and_within_the_size_limit()
    {
        var policy = Phase1Cases.SessionPolicy(["s3:GetObject", "s3:GetObjectVersion", "s3:GetObjectAttributes", "s3:GetObjectVersionAttributes"],
            ["arn:aws:s3:::drtest-d01-20270115-ab12-stg-0a1b2c/ws/*"], ["kms:Decrypt", "kms:GenerateDataKey"], Synthetic.Manifest().Keys[0].Arn);

        Assert.Null(StsRoleCredentialSource.ValidateSessionPolicy(policy));
        Assert.DoesNotContain("Deny", policy, StringComparison.Ordinal);
    }

    // ---------------- RV-12 inspection support (not live evidence) ----------------

    private const string Bucket = "drtest-d01-20270115-ab12-stg-0a1b2c";

    [Theory]
    [InlineData("{\"Statement\":[{\"Effect\":\"Deny\",\"Principal\":\"*\",\"Action\":\"s3:*\",\"Resource\":[\"arn:aws:s3:::B\",\"arn:aws:s3:::B/*\"],\"Condition\":{\"Bool\":{\"aws:SecureTransport\":\"false\"}}}]}", true)]
    [InlineData("{\"Statement\":{\"Effect\":\"Deny\",\"Principal\":{\"AWS\":\"*\"},\"Action\":[\"s3:*\"],\"Resource\":[\"arn:aws:s3:::B\",\"arn:aws:s3:::B/*\"],\"Condition\":{\"Bool\":{\"aws:SecureTransport\":false}}}}", true)]
    [InlineData("{\"Statement\":[{\"Effect\":\"Deny\",\"Principal\":\"*\",\"Action\":\"s3:*\",\"Resource\":[\"arn:aws:s3:::B/*\"],\"Condition\":{\"Bool\":{\"aws:SecureTransport\":\"false\"}}}]}", false)]
    [InlineData("{\"Statement\":[{\"Effect\":\"Allow\",\"Principal\":\"*\",\"Action\":\"s3:*\",\"Resource\":[\"arn:aws:s3:::B\",\"arn:aws:s3:::B/*\"],\"Condition\":{\"Bool\":{\"aws:SecureTransport\":\"true\"}}}]}", false)]
    [InlineData("{\"Statement\":[{\"Effect\":\"Deny\",\"Principal\":\"*\",\"Action\":\"s3:GetObject\",\"Resource\":[\"arn:aws:s3:::B\",\"arn:aws:s3:::B/*\"],\"Condition\":{\"Bool\":{\"aws:SecureTransport\":\"false\"}}}]}", false)]
    [InlineData("not json", false)]
    public void Secure_transport_inspection_requires_a_complete_explicit_deny(string policy, bool expected) =>
        Assert.Equal(expected, SecureTransportPolicy.DeniesInsecureTransport(policy.Replace("arn:aws:s3:::B", $"arn:aws:s3:::{Bucket}", StringComparison.Ordinal), Bucket));

    [Fact]
    public void RV_12_stays_blocked_and_mandatory()
    {
        var entry = ContractCaseRegistry.Get("RV-12");

        Assert.Equal(ImplementationStatus.BlockedResourceOrPolicyRequirement, entry.Implementation);
        Assert.Equal(CaseClass.Mandatory, entry.Class);
        Assert.Contains("RV-12", RunScope.RequiredCore);
        Assert.DoesNotContain(Phase1Cases.All, c => c.Id == "RV-12");
    }
}
