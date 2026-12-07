using DocRelay.Identity.Application;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;

namespace DocRelay.IntegrationTests.Diagnostics;

/// <summary>
/// NEVER MERGE. Negative controls on PostgreSQL for the consent invariants of ADR-015 Amendment A5 (I01-T02): each
/// planted defect is switched on for one existing test, which must then fail. Without a defect the same tests pass. The
/// test fails on purpose so that CI prints the report. Synthetic data only.
/// </summary>
public sealed class I01T02ConsentMutationTests(PostgresFixture fixture)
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
            ConsentMutation.Active = mutant;
            await test(instance).WaitAsync(TimeSpan.FromSeconds(150), Ct);
            return "PASSED";
        }
        catch (Exception e)
        {
            return "FAILED " + Describe(e);
        }
        finally
        {
            ConsentMutation.Active = null;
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
    public async Task Planted_consent_defects_are_caught_by_the_tests_on_PostgreSQL()
    {
        var lines = new List<string>();

        async Task Case<T>(string? mutant, string name, Func<T> create, Func<T, Task> test)
            where T : IAsyncLifetime =>
            lines.Add($"MUTATION-REPORT mutant={mutant ?? "none"} test={name} result={await RunAsync(mutant, create(), test)}");

        ConsentAtActivationTests Consent() => new(fixture);
        AccountActivationTests Activation() => new(fixture);

        var cases = new (string Mutant, string Name, Func<ConsentAtActivationTests, Task> Test)[]
        {
            ("token-lookup-before-consent", "T7", t => t.T7_A_consent_error_is_the_same_for_every_token_state_and_runs_no_identity_statement()),
            ("acceptance-not-checked", "T3 false", t => t.T3_The_use_case_itself_refuses_a_missing_acceptance_before_any_token_work(false)),
            ("acceptance-not-checked", "T3 null", t => t.T3_The_use_case_itself_refuses_a_missing_acceptance_before_any_token_work(null)),
            ("terms-version-ignores-case", "T4 upper case", t => t.T4_A_terms_version_other_than_the_published_one_is_refused_and_changes_nothing("SYNTHETIC-TERMS-1", "INVALID")),
            ("drift-not-logged", "T29", t => t.T29_A_refused_version_is_marked_by_one_value_free_warning_per_request()),
            ("closed-marketing-dropped", "T22", t => t.T22_Marketing_consent_is_refused_while_no_marketing_version_is_published_and_never_dropped_silently()),
            ("marketing-records-terms-version", "T2", t => t.T2_Granted_marketing_consent_is_a_second_record_with_its_own_version()),
            ("no-consent-record", "T1/T21", t => t.T1_T21_Activation_records_one_terms_acceptance_in_the_request_language_at_the_database_time()),
            ("no-consent-record", "T2", t => t.T2_Granted_marketing_consent_is_a_second_record_with_its_own_version()),
            ("no-consent-record", "T15", t => t.T15_Every_confirmed_account_has_a_terms_record_and_no_pending_account_has_any()),
            ("no-consent-record", "T8 replay", t => t.T8_A_replayed_activation_adds_no_record()),
            ("locale-not-recorded", "T1/T21", t => t.T1_T21_Activation_records_one_terms_acceptance_in_the_request_language_at_the_database_time()),
            ("marketing-recorded-without-consent", "T1 declined", t => t.T1_Declined_marketing_consent_writes_no_marketing_record()),
            ("marketing-recorded-without-consent", "T15", t => t.T15_Every_confirmed_account_has_a_terms_record_and_no_pending_account_has_any()),
        };

        // Controls of the harness itself: without a planted defect the same tests pass.
        foreach (var (_, name, test) in cases.DistinctBy(static c => c.Name))
        {
            await Case(null, name, Consent, test);
        }

        await Case(null, "T9 (activation)", Activation, t => t.A_rejected_password_rolls_back_the_token_consumption_and_leaves_the_account_pending());

        foreach (var (mutant, name, test) in cases)
        {
            await Case(mutant, name, Consent, test);
        }

        await Case("commit-on-password-rejection", "T9 (activation)", Activation, t => t.A_rejected_password_rolls_back_the_token_consumption_and_leaves_the_account_pending());

        foreach (var line in lines)
        {
            TestContext.Current.SendDiagnosticMessage(line);
            Console.WriteLine(line);
        }

        Assert.Fail("NEVER MERGE: diagnostic report above.\n" + string.Join("\n", lines));
    }
}
