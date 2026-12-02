using System.Text.Json;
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

    /// <param name="runDirectory">Operator-owned directory OUTSIDE the repository for evidence, the budget ledger
    /// and the stop channel; null for offline tests (no ledger, no stop channel).</param>
    public static async Task<RemoteRunReport> RunPhase1Async(
        IEnvironmentSource env, IFileSource files, IClock clock, TextWriter evidenceOutput, string commitSha, CancellationToken ct,
        string? runDirectory = null)
    {
        var gate = new RemoteExecutionGate(env, files, clock).Evaluate();
        if (gate.State != GateState.Open || gate.Configuration is null || gate.Manifest is null)
        {
            return new RemoteRunReport(gate, null, [], null);
        }

        try
        {
            return await RunOpenAsync(gate, clock, evidenceOutput, commitSha, runDirectory, ct);
        }
#pragma warning disable CA1031 // No exception may escape unsanitized into test output.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new RemoteRunReport(gate, null, [], null, Failure: $"harness failure: {ex.GetType().Name} (details withheld)");
        }
    }

    private static async Task<RemoteRunReport> RunOpenAsync(
        GateDecision gate, IClock clock, TextWriter evidenceOutput, string commitSha, string? runDirectory, CancellationToken ct)
    {
        var config = gate.Configuration!;
        var manifest = gate.Manifest!;
        var ledgerPath = runDirectory is null ? null : Path.Combine(runDirectory, $"budget-{config.RunId}.json");
        var prior = ledgerPath is not null && File.Exists(ledgerPath)
            ? JsonSerializer.Deserialize<BudgetSnapshot>(File.ReadAllText(ledgerPath)) ?? throw new InvalidDataException("budget ledger unreadable")
            : null;
        var budget = new RequestBudget(config.Limits, clock, manifest.Window.NotAfter, prior);
        var stop = new StopController(budget);
        budget.Exhausted += denial => stop.RequestStop($"budget: {denial}");
        using var channel = runDirectory is null ? null : new OperatorStopChannel(runDirectory);
        channel?.Attach();
        var factory = new AwsRoleClientFactory(gate, new BlockedRoleCredentialSource());
        var staging = manifest.Buckets.Single(b => b.LogicalName == "STG").Name;
        var realProvider = true;

        async Task<(IS3Port? Port, string Reason)> Session(RoleAlias role, CancellationToken token)
        {
            var (port, reason) = await factory.CreateAsync(role, null, token);
            realProvider &= port is AwsSdkS3Port;
            return (port is null ? null : new BudgetedS3Port(port, budget, stop), reason);
        }

        var preflight = new ExecutionPreflight(gate, new PreflightPorts(
            new BlockedIdentityVerifier(),
            Session,
            new BlockedKeyInspector(),
            new BlockedRoleInspector(),
            new BlockedInventoryInspector(),
            new BlockedGovernanceInspector(),
            async token =>
            {
                var (port, reason) = await factory.CreateAsync(RoleAlias.Upl, null, token);
                return (port is null ? null : new S3ProbeTransport(port, staging), reason);
            },
            transport => new StopProbe(transport, budget, stop, clock, config.RunId)));
        var report = await preflight.RunAsync(ct);
        if (!report.AllPassed)
        {
            SaveLedger(ledgerPath, budget);
            return new RemoteRunReport(gate, report, [], budget.Snapshot());
        }

        var ports = new Dictionary<RoleAlias, IS3Port>();
        foreach (var role in RoleAliases.All)
        {
            var (port, _) = await Session(role, ct);
            if (port is not null)
            {
                ports[role] = port;
            }
        }

        using var refresher = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        var refreshing = preflight.Probe?.RunRefresherAsync(refresher.Token) ?? Task.CompletedTask;
        var context = new CaseContext(config.RunId, manifest, ports, clock, Task.Delay);
        var writer = new EvidenceWriter(evidenceOutput);
        var coordinator = new RemoteRunCoordinator(context, stop, writer, id => Template(config.RunId, id, commitSha, gate.ManifestSha256!, budget), realProvider);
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
                HttpStatus = verification.HttpStatus,
                ErrorCode = verification.ErrorCode,
                Reason = $"{verification.Verdict}: {verification.Reason}",
                FromRealProvider = realProvider,
            });
        }

        writer.Write(Template(config.RunId, "RUN-SUMMARY", commitSha, gate.ManifestSha256!, budget) with
        {
            Reason = $"stop={stop.IsStopped} ({stop.Reason ?? "none"}); prefixes ws/, rv27-control/, exports/, stop-probe/ under run {config.RunId}",
            FromRealProvider = realProvider,
        });
        SaveLedger(ledgerPath, budget);
        return new RemoteRunReport(gate, report, cases, budget.Snapshot(), verification);
    }

    private static void SaveLedger(string? path, RequestBudget budget)
    {
        if (path is not null)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(budget.Snapshot()));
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
