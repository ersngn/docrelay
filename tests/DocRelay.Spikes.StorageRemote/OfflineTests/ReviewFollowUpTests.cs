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

/// <summary>Regression tests for the PR #21 focused review (CR-RTH-01..05). Offline only; no AWS request.</summary>
public sealed partial class ReviewFollowUpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly EvidenceRecord Template = new(Synthetic.RunId, "RV-01", "abcdef0", "phase-1", "harness", "x", CaseStatus.NotTested,
        EvidenceClass.NotTested, null, null, DenyDetail.None, "x", null, null, 0, 0, 0, 0, 0, new string('0', 64), "", FromRealProvider: false);

    private static FakeS3World PermissiveWorld() => new()
    {
        Allow = (role, op, _) => (role, op) switch
        {
            (RoleAlias.Upl, "PutObject") => true,
            (RoleAlias.Sv, "GetObjectVersion") => true,
            (RoleAlias.Obs, "ListBucketVersions" or "ListBucket") => true,
            _ => false,
        },
    };

    private static (RemoteRunCoordinator Coordinator, StringWriter Evidence, StopController Stop, FakeS3World World) Coordinator(
        Func<string, ImplementationStatus>? statusOf = null, Func<TimeSpan, CancellationToken, Task>? delay = null, FakeS3World? world = null,
        IReadOnlyCollection<RoleAlias>? roles = null)
    {
        world ??= PermissiveWorld();
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var ports = (roles ?? RoleAliases.All).ToDictionary(r => r, r => (IS3Port)new BudgetedS3Port(world.Port(r), budget, stop));
        var context = new CaseContext(Synthetic.RunId, Synthetic.Manifest(), ports, new FakeClock(Synthetic.Now), delay ?? ((_, _) => Task.CompletedTask));
        var output = new StringWriter();
        var coordinator = new RemoteRunCoordinator(context, stop, new EvidenceWriter(output), id => Template with { CaseId = id }, realProvider: false,
            statusOf, TimeSpan.FromMilliseconds(10));
        return (coordinator, output, stop, world);
    }

    private static Func<string, ImplementationStatus> Partial(params string[] ids) =>
        id => ids.Contains(id) ? ImplementationStatus.ImplementedPartialRemoteNotRun : ContractCaseRegistry.Get(id).Implementation;

    // ---------------- CR-RTH-01: partial case evidence integrity ----------------

    [Theory]
    [InlineData(CaseStatus.Passed, CaseCompleteness.Partial, CaseStatus.Incomplete)]
    [InlineData(CaseStatus.Passed, CaseCompleteness.Complete, CaseStatus.Passed)]
    [InlineData(CaseStatus.Failed, CaseCompleteness.Partial, CaseStatus.Failed)]
    [InlineData(CaseStatus.Inconclusive, CaseCompleteness.Partial, CaseStatus.Inconclusive)]
    [InlineData(CaseStatus.DeniedCauseUnproven, CaseCompleteness.Partial, CaseStatus.DeniedCauseUnproven)]
    public void Aggregation_never_turns_a_partial_row_into_a_pass(CaseStatus subchecks, CaseCompleteness completeness, CaseStatus expected) =>
        Assert.Equal(expected, RemoteRunCoordinator.Aggregate("RV-02.1", new CaseOutcome(subchecks, "x"), completeness, "gap").Status);

    [Fact]
    public async Task A_successful_partial_execution_is_recorded_incomplete_with_its_passed_subchecks_and_missing_parts()
    {
        var (coordinator, evidence, _, _) = Coordinator(Partial("RV-02.1"));

        var run = (await coordinator.RunAsync(["RV-02.1"], Ct)).Single();

        Assert.Equal(CaseStatus.Incomplete, run.Outcome.Status);
        Assert.Equal(CaseStatus.Passed, run.Subchecks.Status);
        Assert.Equal(CaseCompleteness.Partial, run.Completeness);
        var line = evidence.ToString();
        Assert.Contains("\"outcome\":\"Incomplete\"", line, StringComparison.Ordinal);
        Assert.Contains("\"subcheckOutcome\":\"Passed\"", line, StringComparison.Ordinal);
        Assert.Contains("\"completeness\":\"partial\"", line, StringComparison.Ordinal);
        Assert.Contains("\"acceptanceLevel\":\"provider-native-only\"", line, StringComparison.Ordinal);
        Assert.Contains("\"class\":\"OfflineFakeOnly\"", line, StringComparison.Ordinal);
        Assert.DoesNotContain("RemoteSynthetic", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_evidence_writer_refuses_any_record_that_would_close_a_partial_row()
    {
        var writer = new EvidenceWriter(new StringWriter());
        var remote = Template with { RunId = Synthetic.RunId, FromRealProvider = true };

        Assert.Throws<InvalidOperationException>(() => writer.Write(remote with
        {
            Outcome = CaseStatus.Passed, Class = EvidenceClass.VerifiedRemoteSynthetic, Completeness = EvidenceCompleteness.Partial,
        }));
        Assert.Throws<InvalidOperationException>(() => writer.Write(remote with
        {
            Outcome = CaseStatus.Passed, Class = EvidenceClass.OfflineFakeOnly, Completeness = EvidenceCompleteness.Partial,
        }));
        Assert.Throws<InvalidOperationException>(() => writer.Write(remote with
        {
            Outcome = CaseStatus.Passed, Class = EvidenceClass.VerifiedRemoteSynthetic, Completeness = EvidenceCompleteness.NotApplicable,
        }));
        Assert.Throws<InvalidOperationException>(() => writer.Write(Template with
        {
            Outcome = CaseStatus.Incomplete, Class = EvidenceClass.PartialRemoteSynthetic, Completeness = EvidenceCompleteness.Partial,
        }));
        writer.Write(remote with { Outcome = CaseStatus.Incomplete, Class = EvidenceClass.PartialRemoteSynthetic, Completeness = EvidenceCompleteness.Partial });
    }

    [Fact]
    public void A_record_cannot_claim_application_level_acceptance()
    {
        var output = new StringWriter();

        new EvidenceWriter(output).Write(Template with { AcceptanceLevel = "application-accepted" });

        Assert.Contains("\"acceptanceLevel\":\"provider-native-only\"", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_characterization_establishes_only_rows_whose_canonical_expectation_is_a_recording()
    {
        var characterized = new CaseOutcome(CaseStatus.CharacterizedLimitation, "observed");

        Assert.Equal(CaseStatus.Inconclusive, RemoteRunCoordinator.Aggregate("RV-02.2", characterized, CaseCompleteness.Complete, "").Status);
        Assert.Equal(CaseStatus.Inconclusive, RemoteRunCoordinator.Aggregate("RV-04.2", characterized, CaseCompleteness.Complete, "").Status);
        Assert.Equal(CaseStatus.CharacterizedLimitation, RemoteRunCoordinator.Aggregate("RV-24b", characterized, CaseCompleteness.Complete, "").Status);
        Assert.Equal(CaseStatus.Incomplete, RemoteRunCoordinator.Aggregate("RV-24g.1", characterized, CaseCompleteness.Partial, "two sessions").Status);
    }

    // ---------------- CR-RTH-02: fail-closed stop-rule enforcement ----------------

    public static TheoryData<CaseStatus> AllStatuses() => new(Enum.GetValues<CaseStatus>());

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public void Every_decisive_case_continues_only_on_an_established_pass(CaseStatus status)
    {
        foreach (var id in ContractCaseRegistry.DecisiveCases)
        {
            Assert.Equal(Continuation.RequirePass, RunScope.ContinuationFor(id));
            Assert.Equal(status == CaseStatus.Passed, RunScope.MayContinue(id, status));
        }
    }

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public void Other_mandatory_cases_halt_on_failure_and_other_rows_are_recorded(CaseStatus status)
    {
        Assert.Equal(Continuation.HaltOnFailure, RunScope.ContinuationFor("RV-02.2"));
        Assert.Equal(status != CaseStatus.Failed, RunScope.MayContinue("RV-02.2", status));
        Assert.Equal(Continuation.Record, RunScope.ContinuationFor("RV-24a"));
        Assert.True(RunScope.MayContinue("RV-24a", status));
    }

    [Fact]
    public async Task A_decisive_case_that_only_partially_passes_halts_every_later_case()
    {
        var (coordinator, _, _, world) = Coordinator(Partial("RV-04.2"));

        var runs = await coordinator.RunAsync(["RV-04.2", "RV-04.3", "RV-05.2"], Ct);

        Assert.Equal(CaseStatus.Incomplete, runs.Single(r => r.CaseId == "RV-04.2").Outcome.Status);
        var later = runs.Where(r => r.CaseId == "RV-05.2").Single();
        Assert.Equal(CaseStatus.NotTested, later.Outcome.Status);
        Assert.Contains("decisive case RV-04.2 was not established (Incomplete)", later.Outcome.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(world.Requests, r => r.Contains("05.2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_decisive_case_whose_role_is_unavailable_halts_the_run()
    {
        var (coordinator, _, _, _) = Coordinator(roles: [RoleAlias.Obs]);

        var runs = await coordinator.RunAsync(["RV-04.2", "RV-05.2"], Ct);

        Assert.Equal(CaseStatus.Blocked, runs[0].Outcome.Status);
        Assert.Equal(CaseStatus.NotTested, runs[1].Outcome.Status);
        Assert.Contains("decisive case RV-04.2", runs[1].Outcome.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_operator_evidence_RV01_can_never_open_the_rest_of_a_run()
    {
        var (coordinator, _, _, _) = Coordinator(world: new FakeS3World());

        var runs = await coordinator.RunAsync(["RV-01", "RV-02.1"], Ct);

        Assert.NotEqual(CaseStatus.Passed, runs[0].Outcome.Status);
        Assert.Equal(CaseCompleteness.Complete, runs[0].Completeness); // the workflow is implemented ...
        Assert.Equal(CaseStatus.NotTested, runs[1].Outcome.Status);   // ... but its prerequisite is not satisfied
    }

    // ---------------- CR-RTH-03: persistent budget safety ----------------

    private static string TempDirectory() => Directory.CreateTempSubdirectory("docrelay-runstore-").FullName;

    [Fact]
    public void A_run_identity_can_be_claimed_once_and_never_resumed()
    {
        var dir = TempDirectory();
        try
        {
            var store = new FileRunStore(dir);
            using (var first = store.TryClaim(Synthetic.RunId, new string('a', 64), Synthetic.Now, out _))
            {
                Assert.NotNull(first);
                first.Stopped("operator stop", 1);
            }

            Assert.Null(store.TryClaim(Synthetic.RunId, new string('a', 64), Synthetic.Now, out var again));
            Assert.Contains("no resume", again, StringComparison.Ordinal);
            Assert.Null(new FileRunStore(dir).TryClaim("d01-20270115-cd34", new string('a', 64), Synthetic.Now, out var sameManifest));
            Assert.Contains("manifest was already used", sameManifest, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_corrupt_attempt_marker_blocks_every_new_claim()
    {
        var dir = TempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "attempt-d01-20270101-0000.json"), "{\"runId\":");

            Assert.Null(new FileRunStore(dir).TryClaim(Synthetic.RunId, new string('b', 64), Synthetic.Now, out var reason));
            Assert.Contains("unreadable", reason, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Concurrent_processes_cannot_both_claim_the_same_run()
    {
        var dir = TempDirectory();
        try
        {
            var claims = new RunAttempt?[16];
            Parallel.For(0, claims.Length, i => claims[i] = new FileRunStore(dir).TryClaim(Synthetic.RunId, new string('c', 64), Synthetic.Now, out _));

            Assert.Single(claims, c => c is not null);
            foreach (var claim in claims)
            {
                claim?.Dispose();
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Reservations_are_journaled_durably_before_dispatch_and_reconcile_conservatively()
    {
        var dir = TempDirectory();
        try
        {
            using (var attempt = new FileRunStore(dir).TryClaim(Synthetic.RunId, new string('d', 64), Synthetic.Now, out _)!)
            {
                var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now), journal: attempt);
                budget.TryReserve(new OperationCost(RequestClass.PutClass, 100, 0, 1, 100, 1)).Reservation!.ReleaseStorage();
                budget.TryReserve(new OperationCost(RequestClass.GetClass, 0, 1000, 0, 0, 1)).Reservation!.SettleDownload(10);
                budget.TryReserve(new OperationCost(RequestClass.PutClass, 5, 0, 1, 5, 1)).Reservation!.CancelUndispatched();
            }

            var journal = Path.Combine(dir, $"journal-{Synthetic.RunId}.jsonl");
            var totals = FileRunStore.Reconcile(journal);
            Assert.Equal((3L, 1L, 1L, 0L, 0L, 100L, 10L, 2L, 1L), (totals.Reservations, totals.PutClass, totals.GetClass, totals.StoredObjects,
                totals.StoredBytes, totals.UploadedBytes, totals.MaxDownloadedBytes, totals.EstimatedKms, totals.NotDispatched));

            // A process killed mid-write leaves a truncated last line: it counts as one more ambiguous PUT.
            File.AppendAllText(journal, "{\"Sequence\":4,\"Kind\":\"res");
            var truncated = FileRunStore.Reconcile(journal);
            Assert.True(truncated.TruncatedTail);
            Assert.Equal(2, truncated.PutClass);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_journal_corrupt_before_its_last_line_or_inconsistent_is_never_silently_reconciled()
    {
        Assert.Throws<InvalidDataException>(() => JournalReader.Totals(["garbage", "{\"Sequence\":1,\"Kind\":\"complete\",\"Class\":\"-\"}"]));
        Assert.Throws<InvalidDataException>(() => JournalReader.Totals(["{\"Sequence\":9,\"Kind\":\"not-dispatched\",\"Class\":\"-\"}"]));
    }

    [Fact]
    public async Task If_the_journal_cannot_be_written_nothing_is_dispatched_and_the_run_stops()
    {
        var store = new InMemoryRunStore { FailJournal = true };
        var attempt = store.TryClaim(Synthetic.RunId, new string('e', 64), Synthetic.Now, out _)!;
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now), journal: attempt);
        var stop = new StopController(budget);
        budget.Exhausted += d => stop.RequestStop($"budget: {d}");
        var world = PermissiveWorld();
        var port = new BudgetedS3Port(world.Port(RoleAlias.Upl), budget, stop);

        var put = await port.PutAsync(new PutRequest("b", "k", [1], Payloads.Sha256Base64([1])), Ct);

        Assert.Equal(ResponseKind.NotAttempted, put.Response.Kind);
        Assert.Empty(world.Requests);
        Assert.True(stop.IsStopped);
        Assert.Equal(0, budget.Snapshot().PutClass);
    }

    [Fact]
    public async Task A_second_invocation_of_the_same_run_is_refused_before_any_preflight()
    {
        var store = new InMemoryRunStore();
        var (env, files) = Synthetic.OptIn();
        var adapters = Synthetic.Adapters(new SyntheticControlPlane { Now = Synthetic.Now });
        var first = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", store, Ct, null, adapters, _ => ImplementationStatus.ImplementedRemoteNotRun);

        var second = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", store, Ct, null, adapters, _ => ImplementationStatus.ImplementedRemoteNotRun);

        Assert.NotNull(first.Preflight);
        Assert.Null(second.Preflight);
        Assert.Contains("run attempt refused", second.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_production_adapter_path_blocks_at_X01_because_sdk_internal_credential_retrieval_is_uncontrolled()
    {
        var store = new InMemoryRunStore();
        var (env, files) = Synthetic.OptIn();

        // The production adapter settings, except that the profile resolver is a TRIPWIRE: even if the guard were
        // broken, this offline test could never open the workstation's real AWS profile files. With valid synthetic
        // operator evidence the narrow scope passes the gate; the run must stop at X-01 BEFORE any profile is read,
        // any credential is resolved or anything is sent.
        var resolverCalled = false;
        var production = AdapterEnvironment.Production with
        {
            OperatorCredentials = (_, _) =>
            {
                resolverCalled = true;
                return new OperatorCredentialResult(null, "tripwire");
            },
        };
        Assert.False(production.OperatorCredentialsControlled);

        var report = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", store, Ct,
            null, production, statusOverride: null);

        var x01 = report.Preflight!.Gates.Single(g => g.Id == "X-01");
        Assert.Equal(GateResult.Blocked, x01.Result);
        Assert.Equal(AdapterEnvironment.UncontrolledCredentialRetrieval, x01.Reason);
        Assert.False(resolverCalled);
        Assert.Equal(0, AwsTransport.ProductionClients);
    }

    [Fact]
    public async Task Without_operator_evidence_a_scope_containing_RV01_is_refused_before_any_claim()
    {
        var store = new InMemoryRunStore();
        var (env, files) = Synthetic.OptIn();
        files.Content.Remove(Synthetic.OperatorEvidencePath);

        var tripwire = AdapterEnvironment.Production with { OperatorCredentials = (_, _) => throw new InvalidOperationException("must not be reached") };
        var report = await RemoteHarness.RunPhase1Async(env, files, new FakeClock(Synthetic.Now), new StringWriter(), "abcdef0", store, Ct, null, tripwire, statusOverride: null);

        Assert.Equal(GateState.Invalid, report.Gate.State);
        Assert.Contains("operator evidence is required for an operator-dependent case in scope and is missing", report.Gate.Reasons);
        Assert.NotNull(store.TryClaim(Synthetic.RunId, "unused", Synthetic.Now, out _));
    }

    [Fact]
    public void Refunds_can_never_drive_counters_negative_or_be_applied_twice()
    {
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var reservation = budget.TryReserve(new OperationCost(RequestClass.PutClass, 10, 0, 1, 10, 1)).Reservation!;

        reservation.ReleaseStorage();
        reservation.CancelUndispatched();
        reservation.ReleaseStorage();

        var snapshot = budget.Snapshot();
        Assert.Equal((1L, 0L, 0L), (snapshot.PutClass, snapshot.StoredObjects, snapshot.StoredBytes));
    }

    // ---------------- CR-RTH-04: request-level emergency stop ----------------

    [Fact]
    public async Task A_stop_between_reservation_and_dispatch_sends_nothing_and_refunds_the_reservation()
    {
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var world = PermissiveWorld();
        var port = new BudgetedS3Port(world.Port(RoleAlias.Upl), budget, stop) { BeforeDispatch = () => stop.RequestStop("race") };

        var put = await port.PutAsync(new PutRequest("b", "k", [1], Payloads.Sha256Base64([1])), Ct);

        Assert.Equal(ResponseKind.NotAttempted, put.Response.Kind);
        Assert.Empty(world.Requests);
        Assert.Equal((0L, 0L), (budget.Snapshot().PutClass, budget.Snapshot().StoredObjects));
        Assert.Equal(0, stop.InFlightAtStop);
    }

    [Fact]
    public async Task A_stop_cancels_an_in_flight_request_records_it_and_keeps_it_charged()
    {
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var blocking = new BlockingPort();
        var port = new BudgetedS3Port(blocking, budget, stop);

        var pending = port.PutAsync(new PutRequest("b", "k", [1], Payloads.Sha256Base64([1])), Ct);
        await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        stop.RequestStop("operator stop");
        var put = await pending.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(ResponseKind.Cancelled, put.Response.Kind);
        Assert.Equal(1, stop.InFlightAtStop);
        Assert.Equal(0, stop.InFlight);
        Assert.Equal(1, budget.Snapshot().PutClass);
        Assert.Equal(1, budget.Snapshot().StoredObjects);
    }

    [Fact]
    public void After_a_stop_no_grant_can_be_created_and_no_normal_dispatch_can_begin_but_the_probe_budget_remains()
    {
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var port = new BudgetedS3Port(PermissiveWorld().Port(RoleAlias.Upl), budget, stop);
        stop.RequestStop();

        Assert.Throws<InvalidOperationException>(() => port.PresignBoundPut("b", "k", 1, "c", TimeSpan.FromMinutes(1)));
        Assert.Null(stop.TryBeginDispatch());
        Assert.NotNull(budget.TryReserve(new OperationCost(RequestClass.PutClass, 16, 0, 1, 16, 1), isStopProbe: true).Reservation);
    }

    [Fact]
    public async Task The_operator_signal_is_observed_during_a_case_and_cancels_its_wait()
    {
        var signal = false;
        var (coordinator, _, stop, _) = Coordinator(delay: async (_, token) =>
        {
            Volatile.Write(ref signal, true);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var runs = await coordinator.RunAsync(["RV-13.1"], Ct, () => Volatile.Read(ref signal)).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.True(stop.IsStopped);
        Assert.Equal("operator stop signal", stop.Reason);
        Assert.Equal(CaseStatus.NotTested, runs.Single().Outcome.Status);
        Assert.Contains("cancelled", runs.Single().Outcome.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stop_monitor_interval_is_bounded()
    {
        var stop = new StopController(new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now)));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => StopMonitor.RunAsync(() => false, stop, TimeSpan.FromSeconds(30), Task.Delay, Ct));
        await StopMonitor.RunAsync(() => true, stop, TimeSpan.FromSeconds(1), Task.Delay, Ct);
        Assert.True(stop.Token.IsCancellationRequested);
    }

    private sealed class BlockingPort : IS3Port
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RoleAlias Identity => RoleAlias.Upl;

        public async Task<PutResult> PutAsync(PutRequest request, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new PutResult(ProviderResponse.Ok(), "v");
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

        public Task<(ProviderResponse Response, IReadOnlyList<string>? Names)> ListBucketsAsync(string namePrefix, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> DeleteVersionAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> DeleteLatestAsync(string bucket, string key, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> PutVersionTagsAsync(string bucket, string key, string versionId, IReadOnlyDictionary<string, string> tags, CancellationToken ct) => throw new NotSupportedException();

        public Task<TagResult> GetVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> DeleteVersionTagsAsync(string bucket, string key, string versionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<PutResult> CopyVersionAsync(string sourceBucket, string sourceKey, string sourceVersionId, string destinationBucket, string destinationKey, CancellationToken ct) => throw new NotSupportedException();

        public Task<ConfigResult> GetBucketConfigAsync(string bucket, BucketConfigKind kind, CancellationToken ct) => throw new NotSupportedException();

        public SensitiveGrant PresignBoundPut(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignBoundPutForAgeBoundTest(string bucket, string key, long contentLength, string checksumSha256Base64, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignVersionGetForAgeBoundTest(string bucket, string key, string versionId, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignLatestGetForMarkerCheck(string bucket, string key, TimeSpan lifetime) => throw new NotSupportedException();

        public SensitiveGrant PresignVersionGet(string bucket, string key, string versionId, TimeSpan lifetime, string? contentDisposition, string? cacheControl) => throw new NotSupportedException();

        public Task<GrantResponse> SendGrantAsync(SensitiveGrant grant, GrantRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProviderResponse> AnonymousAsync(HttpMethod method, string bucket, string? key, CancellationToken ct) => throw new NotSupportedException();
    }

    // ---------------- CR-RTH-05: case completeness and readiness validation ----------------

    private static RemoteRunConfiguration Scope(string kind, IReadOnlyList<string> scope, params string[] sets) =>
        Synthetic.Config(c => c with { RunKind = kind, CaseScope = scope, SelectedMechanismSets = sets });

    [Fact]
    public void Scope_structure_rejects_unknown_foreign_unselected_and_prerequisite_free_cases()
    {
        var problems = RunScope.ValidateStructure(Scope(RunKinds.Characterization, ["RV-99", "RV-03.2", "RV-24a", "RV-02.1"], "nonsense"));

        Assert.Contains("unknown mechanism set nonsense", problems);
        Assert.Contains("unknown case is not a Category A case of the Phase 1 plan", problems);
        Assert.Contains("RV-03.2 is not a Category A case of the Phase 1 plan", problems);
        Assert.Contains("RV-24a belongs to a mechanism-specific or optional set that is not selected", problems);
        Assert.Contains("RV-02.1 requires RV-01 in the same run", problems);
    }

    [Fact]
    public void A_full_phase1_scope_must_cover_the_whole_required_plan_and_cannot_proceed_today()
    {
        var partialScope = Scope(RunKinds.FullPhase1, ["RV-01", "RV-02.1"]);
        var fullScope = Scope(RunKinds.FullPhase1, RunScope.RequiredCore);

        Assert.Contains(RunScope.ValidateStructure(partialScope), p => p.StartsWith("full-phase1 scope is missing required case", StringComparison.Ordinal));
        Assert.DoesNotContain(RunScope.ValidateStructure(fullScope), p => p.StartsWith("full-phase1", StringComparison.Ordinal));
        var readiness = RunScope.ValidateReadiness(fullScope);
        Assert.DoesNotContain(readiness, p => p.StartsWith("decisive case", StringComparison.Ordinal));
        Assert.Contains(readiness, p => p.StartsWith("RV-12 cannot run", StringComparison.Ordinal));
        Assert.Contains(readiness, p => p.StartsWith("RV-07.4 cannot run", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness, p => p.StartsWith("RV-26", StringComparison.Ordinal));
    }

    [Fact]
    public void Selected_mechanism_sets_are_required_in_a_full_run_and_unselected_sets_are_not()
    {
        var withD8 = RunScope.ValidateStructure(Scope(RunKinds.FullPhase1, RunScope.RequiredCore, "D8"));

        Assert.Contains("full-phase1 scope is missing required case RV-24a", withD8);
        Assert.DoesNotContain(withD8, p => p.Contains("RV-14", StringComparison.Ordinal));
    }

    [Fact]
    public void A_narrow_characterization_scope_is_structurally_valid_only_with_its_prerequisites()
    {
        Assert.Empty(RunScope.ValidateStructure(Scope(RunKinds.Characterization, ["RV-01", "RV-02.1"])));
        Assert.Equal(["RV-01", "RV-04.2", "RV-05.1", "RV-26"], RunScope.Prerequisites("RV-05.2"));
        Assert.Contains("RV-23b requires RV-23a in the same run", RunScope.ValidateStructure(Scope(RunKinds.Characterization, ["RV-01", "RV-26", "RV-04.2", "RV-04.3", "RV-05.1", "RV-05.2", "RV-05.3", "RV-31.1", "RV-23b"], "conditional-writes")));
    }

    [Fact]
    public void Every_category_A_row_is_planned_exactly_once_and_belongs_to_the_core_or_one_mechanism_set()
    {
        var planned = RemoteRunCoordinator.Plan.SelectMany(g => g).ToList();
        var categoryA = ContractCaseRegistry.Entries.Where(e => e.Category == "A").Select(e => e.Id).ToList();
        var sets = RunScope.MechanismSets.Values.SelectMany(v => v).ToList();

        Assert.Equal(78, categoryA.Count);
        Assert.Equal(planned.Count, planned.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(categoryA.Order(StringComparer.Ordinal), planned.Order(StringComparer.Ordinal));
        Assert.Equal(planned.Order(StringComparer.Ordinal), RunScope.RequiredCore.Concat(sets).Order(StringComparer.Ordinal));
        Assert.Empty(RunScope.RequiredCore.Intersect(sets));
    }

    [Fact]
    public void Implementation_counts_reconcile_with_the_registry()
    {
        var counts = ContractCaseRegistry.Entries.GroupBy(e => e.Implementation).ToDictionary(g => g.Key, g => g.Count());

        Assert.Equal(59, counts[ImplementationStatus.ImplementedRemoteNotRun]);
        Assert.Equal(2, counts[ImplementationStatus.ImplementedOperatorDependentRemoteNotRun]);
        Assert.Equal(5, counts[ImplementationStatus.ImplementedPartialRemoteNotRun]);
        Assert.False(counts.ContainsKey(ImplementationStatus.BlockedDependencyApproval));
        Assert.Equal(3, counts[ImplementationStatus.BlockedResourceOrPolicyRequirement]);
        Assert.Equal(4, counts[ImplementationStatus.NotYetImplemented]);
        Assert.Equal(5, counts[ImplementationStatus.OptionalNotImplemented]);
        Assert.Equal(13, counts[ImplementationStatus.NotPhase1]);
        Assert.Equal(66, Phase1Cases.All.Count);
    }

    [GeneratedRegex(@"RV-[0-9]{2}[a-z]?(?:\.[0-9a-z]+)?")]
    private static partial Regex CaseId();

    [Fact]
    public void Case_dependencies_match_the_merged_matrix()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        var matrix = File.ReadAllText(Path.Combine(dir!.FullName, "docs/architecture/storage-remote-validation-matrix.md"));
        var section = matrix[matrix.IndexOf("## 2. Category A", StringComparison.Ordinal)..matrix.IndexOf("## 3. Category B", StringComparison.Ordinal)];
        var known = ContractCaseRegistry.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var line in section.Split('\n').Where(l => l.StartsWith("| RV-", StringComparison.Ordinal)))
        {
            var cells = line.Split('|').Select(c => c.Trim()).ToArray();
            var id = cells[1];
            var expected = CaseId().Matches(cells[12]).Select(m => m.Value).ToList();
            if (Regex.IsMatch(cells[8], @"^(RV-[0-9.a-z]+)(,\s*RV-[0-9.a-z]+)*$"))
            {
                expected.AddRange(CaseId().Matches(cells[8]).Select(m => m.Value).Where(v => !expected.Contains(v)));
            }

            expected = expected.Where(d => d != id && known.Contains(d)).ToList();
            Assert.True(expected.SequenceEqual(ContractCaseRegistry.Dependencies(id)), $"{id}: dependencies drifted from the matrix");
        }
    }
}
