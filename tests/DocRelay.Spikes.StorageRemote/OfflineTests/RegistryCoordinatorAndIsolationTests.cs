using System.Text.RegularExpressions;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>Registry completeness, coordinator ordering and stop rule, and test-only isolation.</summary>
public sealed partial class RegistryCoordinatorAndIsolationTests
{
    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    [GeneratedRegex(@"^\| (RV-[0-9]{2}[a-z]?(?:\.[0-9a-z]+)?) \| [^|]* \| ([A-E])[^|]* \| [^|]* \| [^|]* \| [^|]* \| [^|]* \| [^|]* \| [^|]* \| [^|]* \| [^|]* \| [^|]* \| (M|MS|O)\b", RegexOptions.Multiline)]
    private static partial Regex MatrixRow();

    [Fact]
    public void Registry_matches_the_merged_matrix_section_2_exactly()
    {
        var matrix = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs/architecture/storage-remote-validation-matrix.md"));
        var section = matrix[matrix.IndexOf("## 2. Category A", StringComparison.Ordinal)..matrix.IndexOf("## 3. Category B", StringComparison.Ordinal)];
        var rows = MatrixRow().Matches(section).Select(m => (Id: m.Groups[1].Value, Category: m.Groups[2].Value, Class: m.Groups[3].Value)).ToList();

        Assert.Equal(91, rows.Count);
        Assert.Equal(rows.Select(r => r.Id), ContractCaseRegistry.Entries.Select(e => e.Id));
        foreach (var (entry, row) in ContractCaseRegistry.Entries.Zip(rows))
        {
            Assert.Equal(row.Category, entry.Category);
            Assert.Equal(row.Class switch { "M" => CaseClass.Mandatory, "MS" => CaseClass.MechanismSpecific, _ => CaseClass.Optional }, entry.Class);
        }

        Assert.Equal(40, ContractCaseRegistry.Entries.Count(e => e.Class == CaseClass.Mandatory));
        Assert.Equal(41, ContractCaseRegistry.Entries.Count(e => e.Class == CaseClass.MechanismSpecific));
        Assert.Equal(10, ContractCaseRegistry.Entries.Count(e => e.Class == CaseClass.Optional));
    }

    [Fact]
    public void Registry_is_complete_and_consistent_with_the_implemented_cases() =>
        Assert.Empty(ContractCaseRegistry.Validate());

    [Fact]
    public void No_case_is_marked_executed_and_every_non_implemented_case_has_a_reason()
    {
        Assert.All(ContractCaseRegistry.Entries, e => Assert.Equal(ExecutionStatus.NotRun, e.Execution));
        Assert.All(ContractCaseRegistry.Entries.Where(e => e.Implementation != ImplementationStatus.ImplementedRemoteNotRun),
            e => Assert.False(string.IsNullOrWhiteSpace(e.Reason)));
    }

    [Fact]
    public void Runnable_cases_are_the_intersection_of_implemented_scope_and_authorization()
    {
        var runnable = ContractCaseRegistry.RunnableIds(["RV-01", "RV-12", "RV-04.2", "RV-99"], ["RV-01", "RV-12"]);

        Assert.Equal(["RV-01"], runnable);
    }

    [Fact]
    public void Every_implemented_case_is_in_the_runbook_plan_and_uses_only_phase1_identities()
    {
        var planned = RemoteRunCoordinator.Plan.SelectMany(g => g).ToHashSet(StringComparer.Ordinal);
        Assert.All(Phase1Cases.All, c =>
        {
            Assert.Contains(c.Id, planned);
            Assert.NotEmpty(c.Identities);
        });
        Assert.Equal(planned.Count, RemoteRunCoordinator.Plan.Sum(g => g.Count));
    }

    private static (RemoteRunCoordinator Coordinator, StringWriter Evidence, StopController Stop, FakeS3World World) Coordinator()
    {
        var world = new FakeS3World
        {
            // Permission table of the fake (Phase 1 design, simplified): upl writes ws/*; sv reads by version; obs lists.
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
        var output = new StringWriter();
        var template = new EvidenceRecord(Synthetic.RunId, "RV-01", "abcdef0", "phase-1", "harness", "x", CaseStatus.NotTested, EvidenceClass.NotTested,
            null, null, DenyDetail.None, "x", null, null, 0, 0, 0, 0, 0, new string('0', 64), "", FromRealProvider: false);
        return (new RemoteRunCoordinator(context, stop, new EvidenceWriter(output), id => template with { CaseId = id }, realProvider: false), output, stop, world);
    }

    [Fact]
    public async Task Against_the_fake_the_exact_version_and_size_cases_pass_but_are_recorded_as_fake_only()
    {
        var (coordinator, evidence, _, _) = Coordinator();

        var runs = await coordinator.RunAsync(["RV-02.1", "RV-04.2", "RV-04.3", "RV-05.2"], TestContext.Current.CancellationToken);

        Assert.All(runs, r => Assert.True(r.Outcome.Status == CaseStatus.Passed, $"{r.CaseId}: {r.Outcome.Status} {r.Outcome.Reason}"));
        Assert.DoesNotContain("VerifiedRemoteSynthetic", evidence.ToString(), StringComparison.Ordinal);
        Assert.Contains("OfflineFakeOnly", evidence.ToString(), StringComparison.Ordinal);
        // The manifest hash is the one permitted 64-hex value; everything else must be free of sensitive patterns.
        Assert.False(EvidenceSanitizer.ContainsSensitive(evidence.ToString().Replace(new string('0', 64), "manifest-hash", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_provider_that_ignores_the_signed_length_fails_RV_04_2_and_halts_the_run()
    {
        var (coordinator, _, _, world) = Coordinator();
        world.IgnoreSignedLength = true;

        var runs = await coordinator.RunAsync(["RV-04.2", "RV-05.2", "RV-03.1"], TestContext.Current.CancellationToken);

        Assert.Equal(CaseStatus.Failed, runs.Single(r => r.CaseId == "RV-04.2").Outcome.Status);
        Assert.All(runs.Where(r => r.CaseId != "RV-04.2"), r => Assert.Equal(CaseStatus.NotTested, r.Outcome.Status));
    }

    [Fact]
    public async Task Order_follows_the_runbook_plan_not_the_requested_order()
    {
        var (coordinator, _, _, _) = Coordinator();

        var runs = await coordinator.RunAsync(["RV-05.2", "RV-02.1", "RV-01"], TestContext.Current.CancellationToken);

        Assert.Equal(["RV-01", "RV-02.1", "RV-05.2"], runs.Select(r => r.CaseId));
    }

    [Fact]
    public async Task A_stop_request_turns_every_remaining_case_into_not_tested_without_requests()
    {
        var (coordinator, _, stop, world) = Coordinator();
        stop.RequestStop();

        var runs = await coordinator.RunAsync(["RV-02.1", "RV-04.2"], TestContext.Current.CancellationToken);

        Assert.All(runs, r => Assert.Equal(CaseStatus.NotTested, r.Outcome.Status));
        Assert.Empty(world.Requests);
    }

    [Fact]
    public async Task Missing_identities_and_unmodelled_operations_become_blocked_or_inconclusive_never_passed()
    {
        var world = new FakeS3World();
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var onlyUpl = new Dictionary<RoleAlias, IS3Port> { [RoleAlias.Upl] = new BudgetedS3Port(world.Port(RoleAlias.Upl), budget, stop) };
        var context = new CaseContext(Synthetic.RunId, Synthetic.Manifest(), onlyUpl, new FakeClock(Synthetic.Now), (_, _) => Task.CompletedTask);
        var template = new EvidenceRecord(Synthetic.RunId, "RV-01", "abcdef0", "phase-1", "harness", "x", CaseStatus.NotTested, EvidenceClass.NotTested,
            null, null, DenyDetail.None, "x", null, null, 0, 0, 0, 0, 0, new string('0', 64), "", FromRealProvider: false);
        var coordinator = new RemoteRunCoordinator(context, stop, new EvidenceWriter(new StringWriter()), id => template with { CaseId = id }, realProvider: false);

        var runs = await coordinator.RunAsync(["RV-02.1", "RV-24e"], TestContext.Current.CancellationToken);

        Assert.All(runs, r => Assert.NotEqual(CaseStatus.Passed, r.Outcome.Status));
        Assert.Contains(runs, r => r.Outcome.Status == CaseStatus.Blocked);
    }

    /// <summary>Hypothetical statuses (every row complete) used ONLY to reach the network-stage code paths.</summary>
    private static ImplementationStatus AllComplete(string id) => ImplementationStatus.ImplementedRemoteNotRun;

    [Fact]
    public async Task A_fully_opted_in_run_with_synthetic_adapters_runs_the_real_preflight_offline_and_fails_closed_at_X03()
    {
        var (env, files) = Synthetic.OptIn();
        var aws = new SyntheticControlPlane { Now = Synthetic.Now };

        var report = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", new InMemoryRunStore(),
            TestContext.Current.CancellationToken, null, Synthetic.Adapters(aws), AllComplete);

        Assert.Null(report.Failure);
        Assert.Equal([GateResult.Passed, GateResult.Passed, GateResult.Passed, GateResult.Failed],
            report.Preflight!.Gates.Take(4).Select(g => g.Result));
        Assert.Empty(report.Cases);
        Assert.Contains(aws.Requests, r => r.Operation == "GetCallerIdentity");
        Assert.Contains(aws.Requests, r => r.Operation == "AssumeRole" && r.Form("RoleArn")!.EndsWith("/drtest-observer", StringComparison.Ordinal));
        Assert.Equal(0, AwsTransport.ProductionClients);
    }

    [Fact]
    public async Task Without_a_conforming_operator_profile_the_run_is_blocked_at_X01_without_any_request()
    {
        var (env, files) = Synthetic.OptIn();
        var aws = new SyntheticControlPlane { Now = Synthetic.Now };
        var noProfile = new AdapterEnvironment(aws.Transport, (_, _) => new OperatorCredentialResult(null, "the approved operator profile does not exist"), OperatorCredentialsControlled: true);

        var report = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", new InMemoryRunStore(),
            TestContext.Current.CancellationToken, null, noProfile, AllComplete);

        Assert.Equal(GateResult.Blocked, report.Preflight!.Gates.Single(g => g.Id == "X-01").Result);
        Assert.Empty(aws.Requests);
    }

    [Fact]
    public async Task Without_opt_in_the_harness_returns_before_any_adapter_is_created()
    {
        var report = await RemoteHarness.RunPhase1Async(new FakeEnvironment(), new FakeFiles(), new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0",
            new InMemoryRunStore(), TestContext.Current.CancellationToken);

        Assert.Equal(GateState.NotOptedIn, report.Gate.State);
        Assert.Null(report.Preflight);
    }

    [Fact]
    public void The_harness_references_no_emulator_fixture_and_no_production_assembly()
    {
        var references = typeof(RemoteHarness).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith("Testcontainers", StringComparison.Ordinal));
        Assert.DoesNotContain(references, r => r.StartsWith("DocRelay.", StringComparison.Ordinal));
        Assert.DoesNotContain(typeof(RemoteHarness).Assembly.GetTypes(), t => t.Name.Contains("SeaweedFs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("AWSSDK.S3", references);
    }

    [Fact]
    public void No_production_project_references_the_harness()
    {
        var root = RepositoryRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => File.ReadAllText(p).Contains("Spikes.StorageRemote", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void The_remote_entry_test_is_explicit_and_carries_the_remote_trait()
    {
        var method = typeof(RemoteTests.Phase1RemoteRunTests).GetMethod(nameof(RemoteTests.Phase1RemoteRunTests.Phase1_provider_contract_run))!;
        var fact = method.GetCustomAttributes(typeof(FactAttribute), false).Cast<FactAttribute>().Single();
        var trait = typeof(RemoteTests.Phase1RemoteRunTests).GetCustomAttributes(typeof(TraitAttribute), false).Cast<TraitAttribute>().Single();

        Assert.True(fact.Explicit);
        Assert.Equal((HarnessConstants.RemoteTraitName, HarnessConstants.RemoteTraitValue), (trait.Name, trait.Value));
    }

    [Fact]
    public void Ci_excludes_the_remote_trait_and_has_no_cloud_credentials()
    {
        var ci = File.ReadAllText(Path.Combine(RepositoryRoot(), ".github/workflows/ci.yml"));

        Assert.Contains("--filter-not-trait \"Category=RemoteAws\"", ci, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token: write", ci, StringComparison.Ordinal);
        Assert.DoesNotContain("aws-actions", ci, StringComparison.Ordinal);
        Assert.DoesNotContain("DOCRELAY_REMOTE_HARNESS_MODE", ci, StringComparison.Ordinal);
    }

    [Fact]
    public void Synthetic_payloads_never_exceed_the_single_boundary_length()
    {
        Assert.Equal(HarnessConstants.BoundaryOversizeBytes, Payloads.Synthetic(HarnessConstants.BoundaryOversizeBytes, 1).LongLength);
        Assert.Throws<ArgumentOutOfRangeException>(() => Payloads.Synthetic(HarnessConstants.BoundaryOversizeBytes + 1, 1));
        Assert.Equal(25_000_000, HarnessConstants.ApplicationUploadLimitBytes);
    }

    [Fact]
    public async Task Scoped_cases_that_cannot_run_are_reported_blocked_and_an_unevaluable_stop_rule_case_halts_the_run()
    {
        var (coordinator, _, _, world) = Coordinator();

        var runs = await coordinator.RunAsync(["RV-26", "RV-02.2", "RV-07.1"], TestContext.Current.CancellationToken);

        // The fake models no session-policy narrowing: RV-26 cannot be established, so the decisive rule halts.
        Assert.NotEqual(CaseStatus.Passed, runs.Single(r => r.CaseId == "RV-26").Outcome.Status);
        Assert.Equal(CaseStatus.NotTested, runs.Single(r => r.CaseId == "RV-02.2").Outcome.Status);
        Assert.Equal(CaseStatus.NotTested, runs.Single(r => r.CaseId == "RV-07.1").Outcome.Status);
        Assert.DoesNotContain(world.Requests, r => r.StartsWith("del:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_external_stop_signal_stops_before_the_next_case()
    {
        var (coordinator, _, stop, world) = Coordinator();

        var runs = await coordinator.RunAsync(["RV-02.1", "RV-05.2"], TestContext.Current.CancellationToken, () => true);

        Assert.True(stop.IsStopped);
        Assert.All(runs, r => Assert.Equal(CaseStatus.NotTested, r.Outcome.Status));
        Assert.Empty(world.Requests);
    }

    [Fact]
    public async Task An_unavailable_version_count_is_inconclusive_never_failed_or_passed()
    {
        var (coordinator, _, _, world) = Coordinator();
        world.Allow = (role, op, _) => (role, op) is (RoleAlias.Upl, "PutObject") or (RoleAlias.Sv, "GetObjectVersion");

        var runs = await coordinator.RunAsync(["RV-05.2"], TestContext.Current.CancellationToken);

        Assert.Equal(CaseStatus.Inconclusive, runs.Single().Outcome.Status);
    }

    [Fact]
    public async Task A_hand_constructed_open_gate_cannot_unlock_the_factory_or_the_preflight()
    {
        var (env, files) = Synthetic.OptIn();
        var real = new RemoteExecutionGate(env, files, new FakeClock(Synthetic.Now)).Evaluate();
        var forged = new GateDecision(GateState.Open, ["forged"], real.Configuration, real.Manifest, real.ManifestSha256);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AwsRoleClientFactory(forged, new BlockedRoleCredentialSource()).CreateAsync(RoleAlias.Upl, null, TestContext.Current.CancellationToken));
        var report = await new ExecutionPreflight(forged, null!).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(GateResult.Failed, report.Gates[0].Result);
        Assert.True(real.IssuedByGate);
    }
}
