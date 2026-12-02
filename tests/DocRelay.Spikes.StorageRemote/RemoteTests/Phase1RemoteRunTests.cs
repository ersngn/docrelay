using DocRelay.Spikes.StorageRemote.Configuration;
using DocRelay.Spikes.StorageRemote.Evidence;
using DocRelay.Spikes.StorageRemote.Execution;

namespace DocRelay.Spikes.StorageRemote.RemoteTests;

/// <summary>
/// The single remote entry point. Three independent safeguards keep it from running by accident:
/// (1) <c>Explicit = true</c>: never run unless the runner is told to run explicit tests;
/// (2) the trait <c>Category=RemoteAws</c>, excluded by CI (<c>--filter-not-trait "Category=RemoteAws"</c>);
/// (3) <see cref="RemoteExecutionGate"/>: without the full opt-in the test is SKIPPED with a reason; with an
/// incomplete or invalid opt-in it FAILS closed. It never passes by returning early.
/// Remote execution is NOT authorized in this work item.
/// </summary>
[Trait(HarnessConstants.RemoteTraitName, HarnessConstants.RemoteTraitValue)]
public sealed class Phase1RemoteRunTests
{
    [Fact(Explicit = true)]
    public async Task Phase1_provider_contract_run()
    {
        var env = new ProcessEnvironmentSource();
        var files = new OperatorFileSource();
        var clock = new SystemClock();
        var gate = new RemoteExecutionGate(env, files, clock).Evaluate();
        switch (gate.State)
        {
            case GateState.NotOptedIn:
                Assert.Skip(string.Join("; ", gate.Reasons));
                return;
            case GateState.Invalid:
                Assert.Fail("remote opt-in is invalid (fail closed): " + EvidenceSanitizer.Sanitize(string.Join("; ", gate.Reasons)));
                return;
            default:
                break;
        }

        // Evidence, the run-attempt marker, the journal and the stop channel live in the run configuration's explicit
        // run directory, canonicalized (symbolic links resolved), OUTSIDE the repository; nothing is overwritten.
        var runDirectory = FileRunStore.Canonicalize(gate.Configuration!.RunDirectory);
        Assert.False(IsInsideRepository(runDirectory), "the run directory must be outside the repository working tree");
        Directory.CreateDirectory(runDirectory);
        var evidencePath = Path.Combine(runDirectory, $"evidence-{gate.Configuration!.RunId}-{DateTime.UtcNow:yyyyMMddTHHmmssZ}.jsonl");
        await using var stream = new FileStream(evidencePath, FileMode.CreateNew, FileAccess.Write);
        await using var evidence = new StreamWriter(stream);
        var report = await RemoteHarness.RunPhase1Async(env, files, clock, evidence, env.Get("DOCRELAY_COMMIT_SHA") ?? "unknown",
            new FileRunStore(runDirectory), TestContext.Current.CancellationToken, runDirectory);
        Assert.True(report.Failure is null, report.Failure);
        var gates = string.Join(", ", report.Preflight?.Gates.Select(g => $"{g.Id}={g.Result}") ?? []);
        if (report.Preflight is null || !report.Preflight.AllPassed)
        {
            Assert.Fail($"execution preflight did not pass ({gates}); first reason: "
                + EvidenceSanitizer.Sanitize(report.Preflight?.Gates.FirstOrDefault(g => g.Result != GateResult.Passed)?.Reason));
        }

        // Only a complete PASSED case, or a characterization of a row whose canonical expectation is a recorded
        // observation, counts. INCOMPLETE (partial rows) and every other status keep the run open.
        var notPassed = report.Cases
            .Where(c => !(c.Outcome.Status == Results.CaseStatus.Passed
                || (c.Outcome.Status == Results.CaseStatus.CharacterizedLimitation && Contracts.ContractCaseRegistry.CharacterizationCases.Contains(c.CaseId))))
            .Select(c => $"{c.CaseId}={c.Outcome.Status}").ToList();
        Assert.True(notPassed.Count == 0, "cases not passed (see sanitized evidence file): " + string.Join(", ", notPassed));
    }

    private static bool IsInsideRepository(string directory)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(directory)); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")) || Directory.Exists(Path.Combine(dir.FullName, ".git"))
                || File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return true;
            }
        }

        return false;
    }
}
