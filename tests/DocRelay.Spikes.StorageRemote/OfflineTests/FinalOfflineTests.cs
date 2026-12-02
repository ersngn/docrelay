using System.Diagnostics;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Execution;
using DocRelay.Spikes.StorageRemote.Manifest;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.OfflineTests;

/// <summary>Final offline round: operator evidence handoff (RV-01, RV-07.3) and the .NET → Node browser bridge.</summary>
public sealed class FinalOfflineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------------- Operator evidence (section 3) ----------------

    private static IReadOnlyList<string> Validate(Func<OperatorEvidenceDocument, OperatorEvidenceDocument>? edit = null, RemoteRunConfiguration? config = null)
    {
        var manifest = Synthetic.Manifest();
        var doc = Synthetic.OperatorEvidence(manifest, edit);
        var c = config ?? Synthetic.Config(x => x with { CaseScope = ["RV-01", "RV-02.1", "RV-07.3"] });
        return OperatorEvidenceValidator.Validate(doc, c, manifest, CanonicalJson.Sha256Hex(Synthetic.Json(manifest)), Synthetic.Now);
    }

    private static OperatorEvidenceDocument EditAttempt(OperatorEvidenceDocument d, Func<PublicPolicyAttempt, PublicPolicyAttempt> f) =>
        d with { PublicPolicyAttempts = [f(d.PublicPolicyAttempts[0]), .. d.PublicPolicyAttempts.Skip(1)] };

    [Fact]
    public void Complete_bound_reviewed_operator_evidence_is_accepted() => Assert.Empty(Validate());

    public static TheoryData<string, Func<OperatorEvidenceDocument, OperatorEvidenceDocument>> Rejections() => new()
    {
        { "other run", d => d with { RunId = "d01-20270115-ffff" } },
        { "other manifest", d => d with { ManifestSha256 = new string('e', 64) } },
        { "other authorization", d => d with { AuthorizationReference = "OWNER-AUTH-OTHER-002" } },
        { "not reviewed", d => d with { Review = d.Review with { RawRecordsReviewed = false } } },
        { "reviewer not a role", d => d with { Review = d.Review with { ReviewerRole = "some person" } } },
        { "review before observation", d => d with { Review = d.Review with { ReviewedAt = Synthetic.Now.AddHours(-3) } } },
        { "review in the future", d => d with { Review = d.Review with { ReviewedAt = Synthetic.Now.AddMinutes(5) } } },
        { "missing bucket", d => d with { PublicPolicyAttempts = d.PublicPolicyAttempts.Skip(1).ToList() } },
        { "duplicate bucket", d => d with { PublicPolicyAttempts = [.. d.PublicPolicyAttempts, d.PublicPolicyAttempts[0]] } },
        { "policy changed", d => EditAttempt(d, a => a with { ConfigurationAfter = a.ConfigurationAfter with { Policy = new string('f', 64) } }) },
        { "unreviewed configuration", d => EditAttempt(d, a => a with { ConfigurationBefore = a.ConfigurationBefore with { PublicAccessBlock = new string('f', 64) } }) },
        { "account BPA off", d => EditAttempt(d, a => a with { AccountPublicAccessBlockAllOn = false }) },
        { "bucket BPA off", d => EditAttempt(d, a => a with { BucketPublicAccessBlockAllOn = false }) },
        { "objects present", d => EditAttempt(d, a => a with { ObjectVersionsPresent = 1 }) },
        { "after uploads", d => EditAttempt(d, a => a with { SetupState = "after-probe-upload" }) },
        { "stale", d => EditAttempt(d, a => a with { ObservedAt = Synthetic.Now.AddHours(-25) }) },
        { "before last setup change", d => EditAttempt(d, a => a with { ObservedAt = Synthetic.Now.AddHours(-2).AddMinutes(-1) }) },
        { "positive control failed", d => EditAttempt(d, a => a with { PositiveControl = a.PositiveControl with { HttpStatus = 403 } }) },
        { "public policy accepted", d => EditAttempt(d, a => a with { Attempt = a.Attempt with { HttpStatus = 204, ErrorCode = "none", Attribution = "none" } }) },
        { "generic IAM denial", d => EditAttempt(d, a => a with { Attempt = a.Attempt with { Attribution = "ExplicitDenyIdentityPolicy" } }) },
        { "SCP denial", d => EditAttempt(d, a => a with { Attempt = a.Attempt with { Attribution = "ExplicitDenyServiceControlPolicy" } }) },
        { "RCP denial", d => EditAttempt(d, a => a with { Attempt = a.Attempt with { Attribution = "ExplicitDenyResourceControlPolicy" } }) },
        { "simulation missing role", d => d with { PolicySimulations = d.PolicySimulations.Skip(1).ToList() } },
        { "simulation with boundary", d => d with { PolicySimulations = [d.PolicySimulations[0] with { WithoutBoundary = false }, .. d.PolicySimulations.Skip(1)] } },
        { "simulation incomplete", d => d with { PolicySimulations = [d.PolicySimulations[0] with { ActionsEvaluated = 3 }, .. d.PolicySimulations.Skip(1)] } },
    };

    [Theory]
    [MemberData(nameof(Rejections))]
    public void Missing_stale_inconsistent_or_unreviewed_operator_evidence_is_rejected(string label, Func<OperatorEvidenceDocument, OperatorEvidenceDocument> edit) =>
        Assert.True(Validate(edit).Count > 0, label);

    [Fact]
    public void An_invalid_operator_evidence_file_makes_the_gate_invalid_before_any_network_stage()
    {
        var (env, files) = Synthetic.OptIn();
        var manifest = Synthetic.Manifest();
        files.Content[Synthetic.OperatorEvidencePath] = Synthetic.Json(Synthetic.OperatorEvidence(manifest, d => EditAttempt(d, a => a with { Attempt = a.Attempt with { Attribution = "ExplicitDenyServiceControlPolicy" } })));

        var gate = new RemoteExecutionGate(env, files, new FakeClock(Synthetic.Now)).Evaluate();

        Assert.Equal(GateState.Invalid, gate.State);
        Assert.Contains(gate.Reasons, r => r.Contains("BlockPublicPolicy", StringComparison.Ordinal));
    }

    [Fact]
    public void A_scope_without_operator_dependent_cases_needs_no_operator_evidence()
    {
        var (env, files) = Synthetic.OptIn(Synthetic.Config(c => c with { CaseScope = ["RV-01"] }) with { CaseScope = ["RV-01"] });
        files.Content.Remove(Synthetic.OperatorEvidencePath);
        Assert.Equal(GateState.Invalid, new RemoteExecutionGate(env, files, new FakeClock(Synthetic.Now)).Evaluate().State);

        var (env2, files2) = Synthetic.OptIn(Synthetic.Config(c => c with { CaseScope = ["RV-12"], OperatorEvidencePath = "" }));
        files2.Content.Remove(Synthetic.OperatorEvidencePath);
        var gate = new RemoteExecutionGate(env2, files2, new FakeClock(Synthetic.Now)).Evaluate();
        Assert.DoesNotContain(gate.Reasons, r => r.Contains("operator evidence", StringComparison.Ordinal));
    }

    [Fact]
    public void Operator_parts_summarize_without_becoming_provider_evidence()
    {
        var manifest = Synthetic.Manifest();
        var doc = Synthetic.OperatorEvidence(manifest);
        var allowing = Synthetic.OperatorEvidence(manifest, d => d with { PolicySimulations = [d.PolicySimulations[0] with { ActionsAllowed = 2 }, .. d.PolicySimulations.Skip(1)] });

        Assert.Equal(CaseStatus.Passed, OperatorEvidenceValidator.Summarize("RV-01", doc, manifest).Status);
        Assert.StartsWith("OPERATOR_OBSERVED", OperatorEvidenceValidator.Summarize("RV-01", doc, manifest).Reason, StringComparison.Ordinal);
        Assert.Equal(CaseStatus.Blocked, OperatorEvidenceValidator.Summarize("RV-01", null, manifest).Status);
        Assert.Equal(CaseStatus.Failed, OperatorEvidenceValidator.Summarize("RV-07.3", allowing, manifest).Status);
        Assert.Equal(ImplementationStatus.ImplementedOperatorDependentRemoteNotRun, ContractCaseRegistry.Get("RV-01").Implementation);
        Assert.Equal(ImplementationStatus.ImplementedOperatorDependentRemoteNotRun, ContractCaseRegistry.Get("RV-07.3").Implementation);
    }

    [Fact]
    public async Task The_operator_part_is_written_as_its_own_record_and_never_as_remote_evidence()
    {
        var world = new FakeS3World();
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var ports = RoleAliases.All.ToDictionary(r => r, r => (IS3Port)new BudgetedS3Port(world.Port(r), budget, stop));
        var manifest = Synthetic.Manifest();
        var context = new CaseContext(Synthetic.RunId, manifest, ports, new FakeClock(Synthetic.Now), (_, _) => Task.CompletedTask,
            operatorEvidence: Synthetic.OperatorEvidence(manifest));
        var output = new StringWriter();
        var template = new EvidenceRecord(Synthetic.RunId, "RV-01", "abcdef0", "phase-1", "harness", "x", CaseStatus.NotTested, EvidenceClass.NotTested,
            null, null, DenyDetail.None, "x", null, null, 0, 0, 0, 0, 0, new string('0', 64), "", FromRealProvider: false);
        var coordinator = new RemoteRunCoordinator(context, stop, new EvidenceWriter(output), id => template with { CaseId = id }, realProvider: false);

        await coordinator.RunAsync(["RV-01"], Ct);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, l => l.Contains("\"class\":\"OperatorObserved\"", StringComparison.Ordinal) && l.Contains("\"fromRealProvider\":false", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("RemoteSynthetic", StringComparison.Ordinal));
    }

    // ---------------- Browser bridge (section 4) ----------------

    private static (string Script, string Dir) FakeRunner(string body)
    {
        var dir = Directory.CreateTempSubdirectory("docrelay-runner-").FullName;
        var script = Path.Combine(dir, "runner.sh");
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        return (script, dir);
    }

    private static SensitiveGrant Grant(string url = "https://drtest-d01-20270115-ab12-stg-0a1b2c.s3.eu-central-1.amazonaws.com/ws/x?X-Amz-Signature=SYNTHETICSIGNATURE") =>
        new(new Uri(url), "PUT", DateTimeOffset.UtcNow.AddMinutes(5));

    private static BrowserRequest Request(SensitiveGrant? grant = null) =>
        new(BrowserOrigin.Allowed, grant ?? Grant(), "PUT", [1, 2, 3], "application/octet-stream", new Dictionary<string, string> { ["x-amz-checksum-sha256"] = "c3ludGg=" });

    private const string OkResult = "{\"fetchSucceeded\":true,\"status\":200,\"errorName\":null,\"secureContext\":true,\"exposedHeaderNames\":[\"x-amz-version-id\",\"content-length\"],\"sentHeaderNames\":[\"x-amz-checksum-sha256\",\"origin\"]}";

    [Fact]
    public async Task The_grant_travels_only_over_stdin_and_the_result_is_parsed_into_names_only()
    {
        var (script, dir) = FakeRunner($"LEN=$(cat | wc -c)\n[ \"$LEN\" -gt 50 ] || exit 3\necho '{OkResult}'\necho 'https://leak.example/?X-Amz-Signature=x' >&2");
        try
        {
            ProcessStartInfo? started = null;
            var bridge = new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", [script], "remote", TimeSpan.FromSeconds(30)), null, null) { OnStart = i => started = i };

            var result = await bridge.RunAsync(Request(), Ct);

            Assert.True(result.FetchSucceeded);
            Assert.Equal(ResponseKind.Success, result.Response.Kind);
            Assert.Equal(["content-length", "x-amz-version-id"], result.ExposedHeaderNames);
            Assert.DoesNotContain(started!.ArgumentList, a => a.Contains("X-Amz", StringComparison.OrdinalIgnoreCase) || a.Contains("amazonaws", StringComparison.Ordinal));
            Assert.DoesNotContain(started.Environment, e => (e.Value ?? "").Contains("X-Amz", StringComparison.OrdinalIgnoreCase) || e.Key.StartsWith("AWS_", StringComparison.Ordinal));
            Assert.True(started.Environment.Keys.All(k => k is "HOME" or "PATH" or "TMPDIR" or "PLAYWRIGHT_BROWSERS_PATH"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("echo 'not json'")]
    [InlineData("echo '{\"fetchSucceeded\":true}'; echo '{\"fetchSucceeded\":true}'")]
    [InlineData("echo '{\"fetchSucceeded\":true,\"status\":200,\"errorName\":null,\"secureContext\":true,\"exposedHeaderNames\":[],\"sentHeaderNames\":[],\"url\":\"https://x\"}'")]
    [InlineData("exit 1")]
    [InlineData("exit 2")]
    public async Task Malformed_extra_or_failing_runner_output_is_an_unexpected_response(string body)
    {
        var (script, dir) = FakeRunner("cat > /dev/null\n" + body);
        try
        {
            var result = await new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", [script], "remote", TimeSpan.FromSeconds(30)), null, null).RunAsync(Request(), Ct);

            Assert.Equal(ResponseKind.UnexpectedResponse, result.Response.Kind);
            Assert.False(result.FetchSucceeded);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_browser_block_is_reported_as_such()
    {
        var (script, dir) = FakeRunner("cat > /dev/null\necho '{\"fetchSucceeded\":false,\"status\":null,\"errorName\":\"TypeError\",\"secureContext\":true,\"exposedHeaderNames\":[],\"sentHeaderNames\":[]}'");
        try
        {
            var result = await new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", [script], "remote", TimeSpan.FromSeconds(30)), null, null).RunAsync(Request(), Ct);

            Assert.True(result.BlockedByBrowser);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://drtest-x.s3.eu-central-1.amazonaws.com/ws/x")]
    [InlineData("https://127.0.0.1:9000/ws/x")]
    [InlineData("https://drtest-x.s3.us-east-1.amazonaws.com/ws/x")]
    public async Task Remote_mode_refuses_non_s3_targets_without_starting_a_process(string url)
    {
        var started = false;
        var bridge = new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", ["-c", "exit 0"], "remote", TimeSpan.FromSeconds(30)), null, null) { OnStart = _ => started = true };

        var result = await bridge.RunAsync(Request(Grant(url)), Ct);

        Assert.Equal(ResponseKind.NotAttempted, result.Response.Kind);
        Assert.False(started);
    }

    [Fact]
    public async Task Browser_requests_are_budgeted_and_refused_after_a_stop()
    {
        var (script, dir) = FakeRunner($"cat > /dev/null\necho '{OkResult}'");
        try
        {
            var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
            var stop = new StopController(budget);
            var bridge = new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", [script], "remote", TimeSpan.FromSeconds(30)), budget, stop);

            await bridge.RunAsync(Request(), Ct);
            Assert.Equal((1L, 1L), (budget.Snapshot().PutClass, budget.Snapshot().GetClass)); // the PUT and its preflight
            stop.RequestStop();
            var after = await bridge.RunAsync(Request(), Ct);
            Assert.Equal(ResponseKind.NotAttempted, after.Response.Kind);
            Assert.Equal(1L, budget.Snapshot().PutClass);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_stop_kills_a_running_browser_process_and_the_request_stays_charged()
    {
        var (script, dir) = FakeRunner("cat > /dev/null\nsleep 30");
        try
        {
            var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
            var stop = new StopController(budget);
            var bridge = new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", [script], "remote", TimeSpan.FromSeconds(60)), budget, stop);

            var pending = bridge.RunAsync(Request(), Ct);
            await Task.Delay(500, Ct);
            stop.RequestStop();
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(20), Ct);

            Assert.Equal(ResponseKind.Cancelled, result.Response.Kind);
            Assert.Equal(1L, budget.Snapshot().PutClass);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_hanging_browser_is_killed_at_the_timeout()
    {
        var (script, dir) = FakeRunner("cat > /dev/null\nsleep 30");
        try
        {
            var result = await new NodeBrowserBridge(new BrowserBridgeOptions("/bin/sh", [script], "remote", TimeSpan.FromSeconds(1)), null, null)
                .RunAsync(Request(), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

            Assert.Equal(ResponseKind.Timeout, result.Response.Kind);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Browser_cases_are_blocked_without_a_bridge()
    {
        var world = new FakeS3World { Allow = (_, _, _) => true };
        var budget = new RequestBudget(RunLimits.ApprovedPhase1Maxima, new FakeClock(Synthetic.Now));
        var stop = new StopController(budget);
        var ports = RoleAliases.All.ToDictionary(r => r, r => (IS3Port)new BudgetedS3Port(world.Port(r), budget, stop));
        var context = new CaseContext(Synthetic.RunId, Synthetic.Manifest(), ports, new FakeClock(Synthetic.Now), (_, _) => Task.CompletedTask);
        var template = new EvidenceRecord(Synthetic.RunId, "RV-10.2", "abcdef0", "phase-1", "harness", "x", CaseStatus.NotTested, EvidenceClass.NotTested,
            null, null, DenyDetail.None, "x", null, null, 0, 0, 0, 0, 0, new string('0', 64), "", FromRealProvider: false);
        var coordinator = new RemoteRunCoordinator(context, stop, new EvidenceWriter(new StringWriter()), id => template with { CaseId = id }, realProvider: false);

        var runs = await coordinator.RunAsync(["RV-10.2"], Ct);

        Assert.Equal(CaseStatus.Blocked, runs.Single().Outcome.Status);
    }

    [Fact]
    public void The_production_browser_bridge_uses_the_repository_runner_in_remote_mode()
    {
        var options = BrowserBridgeOptions.Remote("/repo");

        Assert.Equal("remote", options.Mode);
        Assert.Equal(["/repo/tests/DocRelay.Spikes.StorageRemote/Browser/browser-runner.mjs"], options.Arguments);
    }
}
