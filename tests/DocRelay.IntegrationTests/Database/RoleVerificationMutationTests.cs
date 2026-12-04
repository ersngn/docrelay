// MUTATION BRANCH ONLY (mutation/p1-c-role-verification; owner decision PC-2, P1-C evidence). Never merged.
// The negative controls of the P1-C integration tests, run once in CI because local Docker is unavailable. Each test
// selects one deliberate defect in RoleVerifyingDataSource (a switch that exists only on this branch), runs the SAME
// check the real test runs, and reports whether that check failed (KILLED) or passed (SURVIVED). It then FAILS ON
// PURPOSE with "MUTATION-REPORT …" so the line appears in the CI log. The first test is the positive control: without
// a defect every check passes.
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using static DocRelay.IntegrationTests.Database.RoleVerificationTests;

namespace DocRelay.IntegrationTests.Database;

[Collection(RoleDriftCollection.Name)]
public sealed class RoleVerificationMutationTests(PostgresFixture db)
{
    private static async Task<string> RunAsync(string? mutant, string check, Func<Task> body)
    {
        RoleVerifyingDataSource.Mutant.Value = mutant;
        try
        {
            var error = await Record.ExceptionAsync(body);
            var outcome = error is null
                ? "PASSED"
                : $"FAILED({error.GetType().Name}: {error.Message.ReplaceLineEndings(" ").Trim()})";
            return $"[{check}: {(outcome.Length > 260 ? outcome[..260] : outcome)}]";
        }
        finally
        {
            RoleVerifyingDataSource.Mutant.Value = null;
        }
    }

    private static Task Sync(Action check)
    {
        check();
        return Task.CompletedTask;
    }

    private static void Report(string mutant, string expectation, IEnumerable<string> results) =>
        Assert.Fail($"MUTATION-REPORT mutant={mutant} expectation={expectation} {string.Join(" ", results)}");

    [Fact]
    public async Task M0_no_defect_every_check_passes()
    {
        var results = new List<string>();
        foreach (var source in new[] { Runtime, Control, Scheduler })
        {
            results.Add(await RunAsync(null, $"T-3 {source.Name}", () => AssertCredentialMatrixAsync(db, source)));
            results.Add(await RunAsync(null, $"T-3b {source.Name}", () => AssertPresetMatrixAsync(db, source)));
            results.Add(await RunAsync(null, $"T-4 {source.Name}", () => Sync(() => AssertSynchronousOpenIsVerified(db, source))));
            results.Add(await RunAsync(null, $"T-5 {source.Name}", () => AssertEveryPhysicalConnectionIsVerifiedAsync(db, source)));
        }

        Report("none", "all-PASSED", results);
    }

    [Fact]
    public async Task M1_the_runtime_source_is_wired_to_another_role() => Report("role-wiring", "T-3-runtime-FAILED",
    [
        await RunAsync("role-wiring", "T-3 runtime", () => AssertCredentialMatrixAsync(db, Runtime)),
        await RunAsync("role-wiring", "T-3 control (unaffected)", () => AssertCredentialMatrixAsync(db, Control)),
    ]);

    [Fact]
    public async Task M2_one_character_of_the_control_refusal_changes() => Report("message", "T-3-control-FAILED",
    [
        await RunAsync("message", "T-3 control", () => AssertCredentialMatrixAsync(db, Control)),
        await RunAsync("message", "T-3 scheduler (unaffected)", () => AssertCredentialMatrixAsync(db, Scheduler)),
    ]);

    [Fact]
    public async Task M3_the_scheduler_is_given_the_runtime_statement() => Report("scheduler-gets-runtime-sql", "T-3b-scheduler-FAILED",
    [
        await RunAsync("scheduler-gets-runtime-sql", "T-3b scheduler", () => AssertPresetMatrixAsync(db, Scheduler)),
        await RunAsync("scheduler-gets-runtime-sql", "T-3 scheduler (credentials alone do not see it)", () => AssertCredentialMatrixAsync(db, Scheduler)),
    ]);

    [Fact]
    public async Task M4_the_runtime_is_given_the_control_statement() => Report("runtime-gets-control-sql", "T-3b-runtime-FAILED",
    [
        await RunAsync("runtime-gets-control-sql", "T-3b runtime", () => AssertPresetMatrixAsync(db, Runtime)),
        await RunAsync("runtime-gets-control-sql", "T-3 runtime (credentials alone do not see it)", () => AssertCredentialMatrixAsync(db, Runtime)),
    ]);

    [Fact]
    public async Task M5_the_synchronous_initializer_does_nothing()
    {
        var results = new List<string>();
        foreach (var source in new[] { Runtime, Control, Scheduler })
        {
            results.Add(await RunAsync("sync-unverified", $"T-4 {source.Name}", () => Sync(() => AssertSynchronousOpenIsVerified(db, source))));
        }

        results.Add(await RunAsync("sync-unverified", "T-3 runtime (asynchronous opens do not see it)", () => AssertCredentialMatrixAsync(db, Runtime)));
        Report("sync-unverified", "T-4-FAILED-for-all-three", results);
    }

    [Fact]
    public async Task M6_a_verification_result_is_remembered()
    {
        var results = new List<string>();
        foreach (var source in new[] { Runtime, Control, Scheduler })
        {
            results.Add(await RunAsync("remember", $"T-5 {source.Name}", () => AssertEveryPhysicalConnectionIsVerifiedAsync(db, source)));
        }

        results.Add(await RunAsync("remember", "T-3 runtime (a fresh data source per credential does not see it)", () => AssertCredentialMatrixAsync(db, Runtime)));
        Report("remember", "T-5-FAILED-for-all-three", results);
    }
}
