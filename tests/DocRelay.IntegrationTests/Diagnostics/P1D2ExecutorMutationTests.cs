using System.Diagnostics;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Diagnostics;

/// <summary>
/// NEVER MERGE. P1-D.2 negative controls of the executors on PostgreSQL, as the real roles: each planted defect is
/// switched on for one existing test, which must then fail. Both tests fail on purpose so that CI prints their report.
/// </summary>
public sealed class P1D2ExecutorMutationTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Describe(Exception e) => $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")[..Math.Min(150, e.Message.Length)]}";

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

        ControlPlaneOutcomeTests ControlOutcome() => new(fixture);
        TenantOutcomeTests TenantOutcome() => new(fixture);
        ControlPlaneTimeoutPolicyTests ControlTimeout() => new(fixture);
        TenantTimeoutPolicyTests TenantTimeout() => new(fixture);
        SessionLimitTests Session() => new(fixture);

        // Controls of the harness itself: without a planted defect the same tests pass.
        await Case(null, "control-plane TB-03", ControlOutcome, t => t.A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event());
        await Case(null, "tenant TB-02", TenantOutcome, t => t.A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event());
        await Case(null, "runtime TC-02", Session, t => t.The_session_limits_are_defaults_that_survive_the_pool_reset("runtime"));

        const string rollback = "rollback-after-failed-commit";
        await Case(rollback, "control-plane TB-03", ControlOutcome, t => t.A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event());
        await Case(rollback, "tenant TB-02", TenantOutcome, t => t.A_commit_the_server_rejects_is_logged_once_as_not_committed_without_a_cleanup_event());

        const string bound = "commit-bound-ignored";
        await Case(bound, "control-plane TB-07", ControlTimeout, t => t.A_commit_held_beyond_the_commit_bound_is_cancelled_by_the_provider_and_reported_as_not_committed());
        await Case(bound, "tenant TB-07", TenantTimeout, t => t.A_commit_held_beyond_the_commit_bound_is_cancelled_by_the_provider_and_reported_as_not_committed());

        const string session = "session-state-ignored";
        await Case(session, "control-plane TB-06", ControlOutcome, t => t.A_lost_answer_to_an_applied_commit_is_ambiguous_and_the_row_is_present());
        await Case(session, "tenant TB-06", TenantOutcome, t => t.A_lost_answer_to_an_applied_commit_is_ambiguous_and_the_row_is_present());
        await Case(session, "control-plane TB-08", ControlTimeout, t => t.An_answer_withheld_beyond_the_commit_bound_after_an_applied_commit_is_ambiguous());
        await Case(session, "tenant TB-08", TenantTimeout, t => t.An_answer_withheld_beyond_the_commit_bound_after_an_applied_commit_is_ambiguous());
        await Case(session, "control-plane TB-13", ControlOutcome, t => t.A_transport_failure_while_the_commit_is_sent_is_ambiguous_not_a_loss_before_the_commit());
        await Case(session, "tenant TB-13", TenantOutcome, t => t.A_transport_failure_while_the_commit_is_sent_is_ambiguous_not_a_loss_before_the_commit());

        const string logged = "exception-logged";
        await Case(logged, "control-plane TB-11", ControlOutcome, t => t.The_executors_events_never_contain_a_parameter_value_or_a_server_message());
        await Case(logged, "tenant TB-11", TenantOutcome, t => t.The_executors_events_never_contain_a_parameter_value_or_a_server_message());

        const string reset = "no-reset-on-close";
        await Case(reset, "control-plane TC-14", ControlTimeout, t => t.A_session_level_change_of_a_limit_by_the_work_does_not_reach_the_next_user_of_the_connection());
        await Case(reset, "tenant TC-14", TenantTimeout, t => t.A_session_level_change_of_a_limit_by_the_work_does_not_reach_the_next_user_of_the_connection());
        await Case(reset, "runtime TC-02", Session, t => t.The_session_limits_are_defaults_that_survive_the_pool_reset("runtime"));

        const string initializer = "limits-in-initializer";
        await Case(initializer, "runtime TC-02", Session, t => t.The_session_limits_are_defaults_that_survive_the_pool_reset("runtime"));
        await Case(initializer, "control TC-02", Session, t => t.The_session_limits_are_defaults_that_survive_the_pool_reset("control"));
        await Case(initializer, "scheduler TC-02", Session, t => t.The_session_limits_are_defaults_that_survive_the_pool_reset("scheduler"));

        await Case("options-first", "runtime TC-13", Session, t => t.Options_in_the_connection_string_cannot_switch_a_limit_off("runtime"));

        Assert.Fail(string.Join("\n", lines));
    }

    /// <summary>
    /// The approved shape of TB-14: control-plane work leaves a command in flight on a second flow and returns a commit
    /// outcome. Time-bounded. Run on the head's order (no rollback after the refused batch) and on the base's order (a
    /// rollback call first, then the same disposal).
    /// </summary>
    [Fact]
    public async Task A_command_in_flight_at_the_control_plane_commit_time_bounded()
    {
        var lines = new List<string>();
        foreach (var mutant in new string?[] { null, "rollback-after-failed-commit" })
        {
            var db = await IsolatedDatabase.CreateAsync(fixture, mutant is null ? "P1D2InFlightHead" : "P1D2InFlightBase");
            var h = IdentityHarness.Create(db);
            Assert.True((await h.RegisterAsync("owner@example.test")).IsSuccess);
            var account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
            var scope = h.Services.CreateAsyncScope();
            var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
            var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
            Task<int>? unawaited = null;

            Mutation.Active = mutant;
            var watch = Stopwatch.StartNew();
            var running = transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
            {
                await context.Set<DocRelayUser>().Where(u => u.Id == account).ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "in-flight"), ct);
                var connection = (NpgsqlConnection)context.Database.GetDbConnection();
                var command = new NpgsqlCommand("SELECT pg_sleep(3)", connection, (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction());
                unawaited = command.ExecuteNonQueryAsync(CancellationToken.None); // never awaited by the work
                return TransactionOutcome.Commit(1);
            }, Ct);
            Mutation.Active = null;

            var ended = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(120), Ct)) == running;
            var elapsed = watch.ElapsedMilliseconds / 100 * 100;
            var result = !ended ? "none" : running.IsCompletedSuccessfully ? "RETURNED A VALUE" : Describe(running.Exception!.GetBaseException());
            var command = unawaited is null ? "not started"
                : !unawaited.IsCompleted ? "still running"
                : unawaited.IsCompletedSuccessfully ? "completed" : Describe(unawaited.Exception!.GetBaseException());
            var stamp = await Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");
            lines.Add($"IN-FLIGHT-REPORT order={(mutant is null ? "head" : "base")} executor-ended={ended} after-ms={elapsed} executor-result=[{result}] " +
                $"unawaited-command=[{command}] write-durable={stamp == "in-flight"}");

            if (ended)
            {
                var next = h.Services.CreateAsyncScope();
                var recovered = await Record.ExceptionAsync(() => next.ServiceProvider.GetRequiredService<IControlPlaneTransaction>()
                    .ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(3)), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
                lines.Add($"IN-FLIGHT-REPORT order={(mutant is null ? "head" : "base")} next-scope={(recovered is null ? "recovered" : Describe(recovered))}");
                foreach (var disposal in new Func<Task>[] { () => next.DisposeAsync().AsTask(), () => scope.DisposeAsync().AsTask(), () => h.DisposeAsync().AsTask(), () => db.DisposeAsync().AsTask() })
                {
                    await Record.ExceptionAsync(() => disposal().WaitAsync(TimeSpan.FromSeconds(30), Ct));
                }
            }
        }

        Assert.Fail(string.Join("\n", lines));
    }
}
