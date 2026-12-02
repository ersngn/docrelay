using Amazon.Runtime;
using DocRelay.Spikes.StorageRemote.Budget;
using DocRelay.Spikes.StorageRemote.Clients;
using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Contracts;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Results;
using DocRelay.Spikes.StorageRemote.Stop;

namespace DocRelay.Spikes.StorageRemote.Execution;

public sealed record RemoteRunReport(
    GateDecision Gate, PreflightReport? Preflight, IReadOnlyList<CaseRun> Cases, BudgetSnapshot? Budget,
    ProbeResult? StopVerification = null, string? Failure = null)
{
    public bool Blocked => Preflight?.Gates.Any(g => g.Result == GateResult.Blocked) == true;
}

/// <summary>Sends probe grants through a raw (unbudgeted) upload-signer port; <see cref="StopProbe"/> budgets each
/// probe itself with the reserved probe capacity.</summary>
public sealed class S3ProbeTransport(IS3Port uploader, string stagingBucket) : IProbeTransport
{
    public Task<ProbeGrant> MintAsync(string key, byte[] payload, TimeSpan lifetime, DateTimeOffset mintedAt, CancellationToken ct)
    {
        var checksum = Payloads.Sha256Base64(payload);
        var grant = uploader.PresignBoundPut(stagingBucket, key, payload.LongLength, checksum, lifetime);
        return Task.FromResult(new ProbeGrant(grant.Url, key, payload, checksum, mintedAt));
    }

    public async Task<ProbeSend> SendAsync(Uri grant, ProbeGrant probe, CancellationToken ct)
    {
        var request = new GrantRequest(GrantMutation.None, null, null, probe.Payload, BodyMode.ContentLength,
            new Dictionary<string, string> { ["x-amz-checksum-sha256"] = probe.ChecksumBase64 });
        var response = await uploader.SendGrantAsync(new SensitiveGrant(grant, "PUT", DateTimeOffset.MaxValue), request, ct);
        return new ProbeSend(response.Response, response.VersionIdHeader);
    }
}

/// <summary>Operator stop channel (H-14): Ctrl-C, or a file named <c>STOP</c> in the run's evidence directory.
/// After a stop, a file named <c>VERIFY-STOP</c> (created by the operator once <c>drtest-stop</c> is confirmed
/// attached) triggers the probe while the process still holds its in-memory grants.</summary>
public sealed class OperatorStopChannel(string directory) : IDisposable
{
    private int _interrupted;

    public void Attach() => Console.CancelKeyPress += OnCancel;

    public bool StopRequested => Volatile.Read(ref _interrupted) == 1 || File.Exists(Path.Combine(directory, "STOP"));

    public bool VerifyRequested => File.Exists(Path.Combine(directory, "VERIFY-STOP"));

    public void Dispose() => Console.CancelKeyPress -= OnCancel;

    private void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        Interlocked.Exchange(ref _interrupted, 1);
    }
}

/// <summary>
/// Composition root for the future authorized Phase 1 run. With the CURRENT dependency approvals the identity
/// verifier, the role credential source and the KMS/IAM/tagging/Access Analyzer inspectors are the fail-closed
/// <c>Blocked*</c> adapters, so a fully opted-in run stops at X-01 with BLOCKED and makes no AWS request.
/// </summary>
public static class RemoteHarness
{
    public static readonly TimeSpan VerifyWindow = StopProbe.MaxGrantAge - TimeSpan.FromMinutes(1);

    /// <param name="store">Claims the immutable run attempt and journals every reservation (CR-RTH-03).</param>
    /// <param name="runDirectory">Operator-owned directory OUTSIDE the repository for the stop channel; null for
    /// offline tests (no stop channel).</param>
    public static async Task<RemoteRunReport> RunPhase1Async(
        IEnvironmentSource env, IFileSource files, IClock clock, TextWriter evidenceOutput, string commitSha, IRunStore store, CancellationToken ct,
        string? runDirectory = null) =>
        await RunPhase1Async(env, files, clock, evidenceOutput, commitSha, store, ct, runDirectory, AdapterEnvironment.Production, statusOverride: null);

    /// <param name="adapters">The real adapters' transport and operator credentials. The public overload (the
    /// remote entry point) always uses <see cref="AdapterEnvironment.Production"/>; offline tests pass a synthetic
    /// one.</param>
    /// <param name="statusOverride">OFFLINE TESTS ONLY: substitutes implementation statuses so the network-stage
    /// code paths can be exercised while the real registry correctly refuses every scope today. The public
    /// overload always passes null.</param>
    internal static async Task<RemoteRunReport> RunPhase1Async(
        IEnvironmentSource env, IFileSource files, IClock clock, TextWriter evidenceOutput, string commitSha, IRunStore store, CancellationToken ct,
        string? runDirectory, AdapterEnvironment adapters, Func<string, ImplementationStatus>? statusOverride)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(adapters);
        var gate = new RemoteExecutionGate(env, files, clock).Evaluate();
        if (gate.State != GateState.Open || gate.Configuration is null || gate.Manifest is null)
        {
            return new RemoteRunReport(gate, null, [], null);
        }

        try
        {
            // CR-RTH-05: readiness before the attempt is claimed and before any client or credential source exists.
            var readiness = RunScope.ValidateReadiness(gate.Configuration, statusOverride);
            if (readiness.Count > 0)
            {
                return new RemoteRunReport(gate, null, [], null, Failure: "scope is not executable: " + string.Join("; ", readiness));
            }

            using var attempt = store.TryClaim(gate.Configuration.RunId, gate.ManifestSha256!, clock.UtcNow, out var claimReason);
            if (attempt is null)
            {
                return new RemoteRunReport(gate, null, [], null, Failure: $"run attempt refused: {claimReason}");
            }

            return await RunOpenAsync(gate, clock, evidenceOutput, commitSha, runDirectory, attempt, adapters, statusOverride, ct);
        }
#pragma warning disable CA1031 // No exception may escape unsanitized into test output.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new RemoteRunReport(gate, null, [], null, Failure: $"harness failure: {ex.GetType().Name} (details withheld)");
        }
    }

    private static async Task<RemoteRunReport> RunOpenAsync(
        GateDecision gate, IClock clock, TextWriter evidenceOutput, string commitSha, string? runDirectory, RunAttempt attempt,
        AdapterEnvironment adapters, Func<string, ImplementationStatus>? statusOverride, CancellationToken ct)
    {
        var config = gate.Configuration!;
        var manifest = gate.Manifest!;
        var budget = new RequestBudget(config.Limits, clock, manifest.Window.NotAfter, attempt);
        var stop = new StopController(budget);
        budget.Exhausted += denial => stop.RequestStop($"budget: {denial}");
        stop.Token.Register(() => TryRecordStop(attempt, stop));
        using var channel = runDirectory is null ? null : new OperatorStopChannel(runDirectory);
        channel?.Attach();

        // Operator stop is monitored for the WHOLE run: credential initialization, identity, read-only preflight,
        // role sessions, cases and waits.
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = channel is null
            ? Task.CompletedTask
            : StopMonitor.RunAsync(() => channel.StopRequested, stop, StopMonitor.DefaultInterval, Task.Delay, monitorCts.Token);
        try
        {
            return await RunMonitoredAsync(gate, clock, evidenceOutput, commitSha, attempt, adapters, statusOverride, budget, stop, channel, ct);
        }
        finally
        {
            await monitorCts.CancelAsync();
            await monitor;
        }
    }

    private static async Task<RemoteRunReport> RunMonitoredAsync(
        GateDecision gate, IClock clock, TextWriter evidenceOutput, string commitSha, RunAttempt attempt, AdapterEnvironment adapters,
        Func<string, ImplementationStatus>? statusOverride, RequestBudget budget, StopController stop, OperatorStopChannel? channel, CancellationToken ct)
    {
        var config = gate.Configuration!;
        var manifest = gate.Manifest!;
        var control = new ControlPlane(budget, stop);
        var transport = adapters.Transport;

        // Operator credentials: validated profile, then resolved once through the control plane (stop, deadline,
        // cancellation, accounting). Any failure leaves only fail-closed adapters.
        AWSCredentials? operatorCredentials = null;
        string unavailableReason;
        if (!adapters.OperatorCredentialsControlled)
        {
            // Fail closed before profile validation, credential resolution or any request (section 6).
            unavailableReason = AdapterEnvironment.UncontrolledCredentialRetrieval;
        }
        else
        {
            var operatorResult = adapters.OperatorCredentials(config, manifest);
            operatorCredentials = operatorResult.Credentials;
            unavailableReason = operatorResult.Reason;
        }

        if (operatorCredentials is not null)
        {
            var resolved = await control.CallAsync(false, t => operatorCredentials.GetCredentialsAsync().WaitAsync(t), ct);
            if (!resolved.Succeeded)
            {
                unavailableReason = $"operator credentials could not be resolved ({resolved.Response.Kind})";
                operatorCredentials = null;
            }
        }

        IIdentityVerifier identity;
        IRoleCredentialSource roleSource;
        if (operatorCredentials is null)
        {
            var reason = unavailableReason.StartsWith("BLOCKED", StringComparison.Ordinal) ? unavailableReason : $"BLOCKED: {unavailableReason}";
            identity = new BlockedIdentityVerifier(reason);
            roleSource = new BlockedRoleCredentialSource(reason);
        }
        else
        {
            identity = new StsIdentityVerifier(operatorCredentials, control, transport);
            roleSource = new StsRoleCredentialSource(operatorCredentials, manifest, config.RunId, control, transport, clock);
        }

        var observer = new CachedRoleCredentials(roleSource, RoleAlias.Obs, clock);
        CredentialSupplier observerSupplier = observer.GetAsync;
        CredentialSupplier operatorSupplier = _ => Task.FromResult(operatorCredentials);
        var keyInspector = new KmsKeyInspector(observerSupplier, control, transport);
        var factory = new AwsRoleClientFactory(gate, roleSource, transport);
        using var sessions = new RoleSessionPool(factory, budget, stop, clock);
        var staging = manifest.Buckets.Single(b => b.LogicalName == "STG").Name;
        var realProvider = transport.IsProduction;

        var preflight = new ExecutionPreflight(gate, new PreflightPorts(
            identity,
            sessions.GetAsync,
            keyInspector,
            new IamRoleInspector(operatorSupplier, control, transport),
            new TagInventoryInspector(observerSupplier, control, transport),
            new AccessAnalyzerInspector(observerSupplier, control, transport),
            async token =>
            {
                // The probe uploader is unbudgeted at the port: StopProbe budgets each probe itself (reserved capacity).
                var (port, reason) = await factory.CreateAsync(RoleAlias.Upl, null, token);
                return (port is null ? null : new S3ProbeTransport(port, staging), reason);
            },
            probeTransport => new StopProbe(probeTransport, budget, stop, clock, config.RunId)));
        var report = await preflight.RunAsync(ct);
        if (!report.AllPassed)
        {
            attempt.Complete(budget.Snapshot());
            return new RemoteRunReport(gate, report, [], budget.Snapshot());
        }

        using var refresher = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        var refreshing = preflight.Probe?.RunRefresherAsync(refresher.Token) ?? Task.CompletedTask;
        var repositoryRoot = RepositoryRoot();
        IBrowserRunner? browser = transport.IsProduction && repositoryRoot is not null
            ? new NodeBrowserBridge(BrowserBridgeOptions.Remote(repositoryRoot), budget, stop)
            : null;
        var context = new CaseContext(config.RunId, manifest, sessions.Ports, clock, Task.Delay, sessions.NarrowedAsync,
            new S3ControlAccountPrivacyReader(observerSupplier, manifest.AccountId, control, transport), keyInspector, gate.OperatorEvidence, browser);
        var writer = new EvidenceWriter(evidenceOutput);
        var coordinator = new RemoteRunCoordinator(context, stop, writer, id => Template(config.RunId, id, commitSha, gate.ManifestSha256!, budget), realProvider,
            statusOverride, prepareIdentities: sessions.PrepareAsync);
        var scoped = ContractCaseRegistry.ScopedIds(config.CaseScope, manifest.AuthorizedCaseIds);
        var cases = await coordinator.RunAsync(scoped, ct, () => channel?.StopRequested == true);
        await refresher.CancelAsync();
        await refreshing;

        ProbeResult? verification = null;
        if (stop.IsStopped && preflight.Probe is not null && channel is not null)
        {
            var until = clock.UtcNow + VerifyWindow;
            while (!channel.VerifyRequested && clock.UtcNow < until && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            verification = channel.VerifyRequested
                ? await preflight.Probe.VerifyStopAsync(ct)
                : new ProbeResult(ProbeVerdict.NoGrantAvailable, 0, "no VERIFY-STOP within the grant window: real-authorization verification INCONCLUSIVE", null, null, null);
            writer.Write(Template(config.RunId, "STOP-PROBE", commitSha, gate.ManifestSha256!, budget) with
            {
                Outcome = verification.Verdict == ProbeVerdict.StopEffective ? CaseStatus.Passed : CaseStatus.Inconclusive,
                Class = verification.Verdict == ProbeVerdict.StopEffective && realProvider ? EvidenceClass.VerifiedRemoteSynthetic : EvidenceClass.Inconclusive,
                Completeness = EvidenceCompleteness.Complete,
                HttpStatus = verification.HttpStatus,
                ErrorCode = verification.ErrorCode,
                Reason = $"{verification.Verdict}: {verification.Reason}",
                FromRealProvider = realProvider,
            });
        }

        writer.Write(Template(config.RunId, "RUN-SUMMARY", commitSha, gate.ManifestSha256!, budget) with
        {
            Reason = $"stop={stop.IsStopped} ({stop.Reason ?? "none"}); in flight at stop={stop.InFlightAtStop} (may have completed at the provider); "
                + $"prefixes ws/, rv27-control/, exports/, stop-probe/ under run {config.RunId}",
            FromRealProvider = realProvider,
        });
        attempt.Complete(budget.Snapshot());
        return new RemoteRunReport(gate, report, cases, budget.Snapshot(), verification);
    }

    private static string? RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    private static void TryRecordStop(RunAttempt attempt, StopController stop)
    {
        try
        {
            attempt.Stopped(stop.Reason ?? "stop", stop.InFlightAtStop);
        }
#pragma warning disable CA1031 // Recording the stop is best effort; the stop itself has already taken effect.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static EvidenceRecord Template(string runId, string caseId, string commitSha, string manifestSha, RequestBudget budget)
    {
        var b = budget.Snapshot();
        var invariant = ContractCaseRegistry.Entries.FirstOrDefault(e => e.Id == caseId)?.Invariant ?? caseId;
        return new EvidenceRecord(runId, caseId, commitSha, "phase-1", "harness", invariant,
            CaseStatus.NotTested, EvidenceClass.NotTested, null, null, DenyDetail.None, "see case", null, null, 0,
            b.PutClass, b.GetClass, b.UploadedBytes, b.DownloadedBytes, manifestSha, string.Empty, FromRealProvider: false);
    }
}
