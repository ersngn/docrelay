using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Messaging;

namespace DocRelay.IntegrationTests.Diagnostics;

/// <summary>
/// NEVER MERGE. Negative controls on PostgreSQL for the two EF Core updates of P1-F and for the checks added after the
/// final review of P1-D.2: each planted defect is switched on for one existing test, which must then fail. The test
/// fails on purpose so that CI prints the report.
/// </summary>
public sealed class P1FinalMutationTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Describe(Exception e)
    {
        var text = $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}";
        return text[..Math.Min(190, text.Length)];
    }

    private static async Task<string> RunAsync<T>(string? mutant, T instance, Func<T, Task> test)
        where T : IAsyncLifetime
    {
        await instance.InitializeAsync();
        try
        {
            Mutation.Active = mutant;
            await test(instance).WaitAsync(TimeSpan.FromSeconds(150), Ct);
            return "PASSED";
        }
        catch (Exception e)
        {
            return "FAILED " + Describe(e);
        }
        finally
        {
            Mutation.Active = null;
            try
            {
                await instance.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct);
            }
            catch (Exception)
            {
                // The report matters, not the cleanup of a throwaway database.
            }
        }
    }

    [Fact]
    public async Task Planted_defects_are_caught_by_the_tests_on_PostgreSQL()
    {
        var lines = new List<string>();

        async Task Case<T>(string? mutant, string name, Func<T> create, Func<T, Task> test)
            where T : IAsyncLifetime =>
            lines.Add($"MUTATION-REPORT mutant={mutant ?? "none"} test={name} result={await RunAsync(mutant, create(), test)}");

        MessagingGeneratedSqlTests Sql() => new(fixture);
        JobRuntimeTests Jobs() => new(fixture);
        TenantOwnershipTests Tenant() => new(fixture);
        ControlPlaneOwnershipTests Control() => new(fixture);

        // Controls of the harness itself: without a planted defect the same tests pass.
        await Case(null, "job statement shape", Sql, t => t.The_job_state_update_lets_the_database_compute_the_fence_and_the_version());
        await Case(null, "job statement behaviour", Sql, t => t.The_job_state_update_never_lowers_the_fence_and_reports_the_rows_it_changed());
        await Case(null, "receipt statement", Sql, t => t.The_idempotency_receipt_sets_exactly_its_two_columns_and_returns_nothing());
        await Case(null, "F04 Q28", Jobs, t => t.Q28_first_claim_starts_from_the_documented_defaults());
        await Case(null, "tenant joined without token", Tenant, t => t.A_context_that_would_join_without_the_ownership_token_is_refused_and_the_transaction_cannot_commit());
        await Case(null, "tenant exception path", Tenant, t => t.An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation());
        await Case(null, "control exception path", Control, t => t.An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation());
        await Case(null, "control rollback-only", Control, t => t.A_rollback_only_transaction_committed_behind_the_executor_is_an_ownership_violation());

        // P1-F: the job state statement.
        await Case("fence-set-to-attempt", "job statement shape", Sql, t => t.The_job_state_update_lets_the_database_compute_the_fence_and_the_version());
        await Case("fence-set-to-attempt", "job statement behaviour", Sql, t => t.The_job_state_update_never_lowers_the_fence_and_reports_the_rows_it_changed());
        await Case("version-not-advanced", "job statement shape", Sql, t => t.The_job_state_update_lets_the_database_compute_the_fence_and_the_version());
        await Case("version-not-advanced", "job statement behaviour", Sql, t => t.The_job_state_update_never_lowers_the_fence_and_reports_the_rows_it_changed());
        await Case("version-not-advanced", "F04 Q28", Jobs, t => t.Q28_first_claim_starts_from_the_documented_defaults());
        await Case("job-ungranted-column", "job statement shape", Sql, t => t.The_job_state_update_lets_the_database_compute_the_fence_and_the_version());
        await Case("job-ungranted-column", "job statement behaviour", Sql, t => t.The_job_state_update_never_lowers_the_fence_and_reports_the_rows_it_changed());
        await Case("job-tenant-filter-ignored", "job statement shape", Sql, t => t.The_job_state_update_lets_the_database_compute_the_fence_and_the_version());

        // P1-F: the idempotency receipt statement.
        await Case("receipt-status-not-written", "receipt statement", Sql, t => t.The_idempotency_receipt_sets_exactly_its_two_columns_and_returns_nothing());
        await Case("receipt-ungranted-column", "receipt statement", Sql, t => t.The_idempotency_receipt_sets_exactly_its_two_columns_and_returns_nothing());

        // P1-D.2: the checks added after the final review.
        await Case("joined-without-token-allowed", "tenant joined without token", Tenant, t => t.A_context_that_would_join_without_the_ownership_token_is_refused_and_the_transaction_cannot_commit());
        await Case("refused-rollback-unreported", "tenant exception path", Tenant, t => t.An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation());
        await Case("refused-rollback-unreported", "control exception path", Control, t => t.An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation());
        await Case("refused-rollback-unreported", "control rollback-only", Control, t => t.A_rollback_only_transaction_committed_behind_the_executor_is_an_ownership_violation());

        Assert.Fail(string.Join("\n", lines));
    }
}
