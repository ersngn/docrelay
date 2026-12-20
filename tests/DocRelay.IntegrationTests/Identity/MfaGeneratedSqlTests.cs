using System.Net;
using System.Text.RegularExpressions;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// GS-1 (standards §7; I04 design §7): the SQL EF Core sends for every I04 write, captured while the flows run through the
/// API as the restricted <c>docrelay_control</c> role. INSERT column lists equal the INSERT grants (never the server time
/// or a terminal timestamp), UPDATEs set only granted state columns, nothing uses RETURNING, the grant consumption keeps
/// the exact resource predicate (never a NULL-matches-anything comparison, SU-8), and no statement reads <c>password_hash</c>
/// except the reviewed credential statement.
/// </summary>
public sealed partial class MfaGeneratedSqlTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly CommandCapture _capture = new();
    private MfaTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(MfaGeneratedSqlTests),
        services => services.ConfigureDbContext<IdentityModuleDbContext>(options => options.AddInterceptors(_capture)));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [GeneratedRegex(@"^INSERT INTO identity\.(?<table>\w+) \((?<columns>[^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex Insert();

    [GeneratedRegex(@"^UPDATE identity\.(?<table>\w+) AS \w+\s+SET (?<sets>.*?)\s+(FROM|WHERE)", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Update();

    private static readonly Dictionary<string, string[]> InsertGrants = new(StringComparer.Ordinal)
    {
        ["mfa_setups"] = ["expires_at", "id", "protected_secret", "session_id", "user_id"],
        ["mfa_recovery_codes"] = ["code_hash", "id", "user_id"],
        ["mfa_challenges"] = ["binding_hash", "expires_at", "failed_attempts", "id", "remember_me", "replaced_session_id", "stamp_hash", "user_id"],
        ["mfa_failure_budgets"] = ["cooldown_until", "factor", "failures", "user_id", "window_started_at"],
        ["step_up_grants"] = ["action", "expires_at", "id", "resource_id", "session_id", "user_id"],
        ["sessions"] = ["audience", "expires_at", "id", "last_seen_at", "persistent", "secret_hash", "security_stamp_hash", "user_id"],
    };

    private static readonly Dictionary<string, string[]> UpdateGrants = new(StringComparer.Ordinal)
    {
        ["mfa_authenticators"] = ["disabled_at", "enabled_at", "last_used_step", "protected_secret"],
        ["mfa_setups"] = ["consumed_at", "superseded_at"],
        ["mfa_recovery_codes"] = ["revoked_at", "used_at"],
        ["mfa_challenges"] = ["consumed_at", "failed_attempts"],
        ["mfa_failure_budgets"] = ["cooldown_until", "failures", "window_started_at"],
        ["step_up_grants"] = ["consumed_at", "superseded_at"],
        ["users"] = ["concurrency_stamp", "security_stamp", "two_factor_enabled"],
        ["sessions"] = ["last_seen_at", "revoked_at"],
    };

    [Fact]
    public async Task GS_1_every_i04_write_lists_exactly_granted_columns_and_returns_nothing()
    {
        var (email, owner) = await _kit.SignedInAsync(); // registration and activation are I01's statements
        _capture.Clear();
        var (setupId, secret) = await _kit.BeginSetupAsync(owner);
        List<string> codes;
        using (var confirmed = await owner.SendAsync(HttpMethod.Post, "/me/mfa/confirm", new { setupId, code = await _kit.CodeAsync(secret) }))
        {
            _kit.AssertStatus(HttpStatusCode.OK, confirmed);
            codes = [.. (await MfaTestKit.JsonAsync(confirmed)).GetProperty("codes").EnumerateArray().Select(static c => c.GetString()!)];
        }

        var enrolled = (Email: email, Secret: secret, RecoveryCodes: codes);
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using (var wrong = await MfaTestKit.VerifyAsync(browser, challenge, "000000"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using (var verified = await MfaTestKit.VerifyAsync(browser, challenge, await _kit.CodeAsync(enrolled.Secret)))
        {
            Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        }

        await browser.RefreshCsrfAsync();
        for (var i = 0; i < 2; i++)
        {
            using var granted = await _kit.StepUpAsync(browser, StepUpActions.MfaDisable);
            Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        }

        using (var disabled = await browser.SendAsync(HttpMethod.Post, "/me/mfa/disable", new { code = enrolled.RecoveryCodes[0] }))
        {
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        }

        var commands = _capture.Commands.ToList();
        var inserts = commands.Select(static c => Insert().Match(c.TrimStart())).Where(static m => m.Success).ToList();
        var updates = commands.Select(static c => Update().Match(c.TrimStart())).Where(static m => m.Success).ToList();
        Assert.NotEmpty(inserts);
        Assert.NotEmpty(updates);
        foreach (var insert in inserts)
        {
            var table = insert.Groups["table"].Value;
            Assert.True(InsertGrants.TryGetValue(table, out var granted) || table == "mfa_authenticators", $"unexpected INSERT into {table}");
            if (granted is not null)
            {
                Assert.Equal(granted, Columns(insert.Groups["columns"].Value));
            }
        }

        foreach (var update in updates)
        {
            var table = update.Groups["table"].Value;
            Assert.True(UpdateGrants.TryGetValue(table, out var granted), $"unexpected UPDATE of {table}");
            var set = Regex.Matches(update.Groups["sets"].Value, "(?<col>\\w+) = ").Select(static m => m.Groups["col"].Value).Distinct().Order(StringComparer.Ordinal);
            Assert.All(set, column => Assert.Contains(column, granted!));
        }

        // No RETURNING on the I04 tables (the reviewed quota upsert RS-26 of A6 keeps its own).
        Assert.DoesNotContain(commands, static c => c.Contains("RETURNING", StringComparison.OrdinalIgnoreCase)
            && (c.Contains("identity.mfa_", StringComparison.Ordinal) || c.Contains("identity.step_up_grants", StringComparison.Ordinal)));
        Assert.DoesNotContain(commands, static c => c.Contains("password_hash", StringComparison.Ordinal)
            && !c.Contains("FROM identity.users WHERE normalized_email", StringComparison.Ordinal));

        // SU-8 (SQL level): the resource-free grant predicate is `resource_id IS NULL`, never a NULL-tolerant comparison.
        var consumptions = commands.Where(static c => c.StartsWith("UPDATE identity.step_up_grants", StringComparison.Ordinal)
            && c.Contains("consumed_at = ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, consumptions.Count); // mfa.setup at setup, mfa.disable at disable
        Assert.All(consumptions, static consumption =>
        {
            Assert.Contains("resource_id IS NULL", consumption, StringComparison.Ordinal);
            Assert.DoesNotContain("IS NOT DISTINCT FROM", consumption, StringComparison.Ordinal);
            Assert.Contains("security_stamp_hash", consumption, StringComparison.Ordinal); // the §5.7 predicate travels with it
        });
    }

    private static string[] Columns(string list) =>
        [.. list.Split(',').Select(static c => c.Trim().Trim('"')).Order(StringComparer.Ordinal)];
}
