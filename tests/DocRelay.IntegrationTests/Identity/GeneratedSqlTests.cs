using System.Text.RegularExpressions;
using DocRelay.Identity.Application.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// The SQL EF Core actually sends for every Identity write, captured while the flows run as the real, restricted
/// <c>docrelay_control</c> role (ADR-015 Amendment A4; remediation §5). A flow that succeeds proves the statements fit the
/// grants; these assertions additionally pin the exact INSERT/UPDATE column lists, the WHERE predicates, the absence of
/// RETURNING (which would need SELECT on the returned columns) and that no statement reads <c>password_hash</c>. Set
/// <c>DOCRELAY_SQL_EVIDENCE</c> to a file path to record the captured statements as review evidence.
/// </summary>
public sealed partial class GeneratedSqlTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly CommandCapture _capture = new();
    private readonly SavepointCapture _savepoints = new();
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(GeneratedSqlTests));
        _h = IdentityHarness.Create(db, configure: services =>
            services.ConfigureDbContext<IdentityModuleDbContext>(options => options.AddInterceptors(_capture, _savepoints)));
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    [Fact]
    public async Task Every_identity_write_lists_exactly_its_granted_columns_and_returns_nothing()
    {
        const string email = "sql-owner@example.test";
        var register = await RunAsync("register (new account)", () => _h.RegisterAsync(email));
        _h.Time.Advance(TimeSpan.FromSeconds(61));
        var resend = await RunAsync("resend (replace token)", () => _h.ResendAsync(email));
        var token = (await _h.QueuedTokensAsync(email))[^1];
        var verify = await RunAsync("verify (consume and activate)", () => _h.VerifyAsync(token));
        await RecordAsync([("register (new account)", register), ("resend (replace token)", resend), ("verify (consume and activate)", verify)]);

        // Exactly the INSERT grant of identity.users: never confirmation, password, display name, phone, lockout end or
        // creation time (they take their defaults), and nothing generated or read back.
        Assert.Equal(
            Sorted(["id", "user_name", "normalized_user_name", "email", "normalized_email", "security_stamp", "concurrency_stamp",
             "phone_number_confirmed", "two_factor_enabled", "lockout_enabled", "access_failed_count", "locale", "time_zone"]),
            Sorted(InsertColumns(Single(register, "INSERT INTO identity.users"))));
        Assert.Equal(["login_provider", "name", "user_id", "value"], Sorted(InsertColumns(Single(register, "INSERT INTO identity.user_tokens"))));
        string[] outbound = ["attempt_count", "available_at", "expires_at", "id", "key_version", "kind", "locale", "max_attempts", "payload", "recipient_email", "status", "user_id"];
        Assert.Equal(outbound, Sorted(InsertColumns(Single(register, "INSERT INTO identity.outbound_messages"))));
        Assert.Equal(outbound, Sorted(InsertColumns(Single(resend, "INSERT INTO identity.outbound_messages"))));

        // Token replacement and consumption: SET value only, conditional on the state that was read.
        foreach (var update in new[] { Single(resend, "UPDATE identity.user_tokens"), Single(verify, "UPDATE identity.user_tokens") })
        {
            Assert.Equal(["value"], SetColumns(update));
            var where = update[update.IndexOf("WHERE ", StringComparison.Ordinal)..].TrimEnd(';');
            Assert.Equal(["login_provider = @", "name = @", "user_id = @", "value = @"],
                Sorted(where["WHERE ".Length..].Split(" AND ").Select(static p => Regex.Replace(p.Trim(), @"@\w+$", "@"))));
        }

        // Activation: the five granted columns, only while pending with the expected (null-safe) concurrency stamp.
        var activation = Single(verify, "UPDATE identity.users");
        Assert.Equal(["concurrency_stamp", "display_name", "email_confirmed", "password_hash", "security_stamp"], Sorted(SetColumns(activation)));
        Assert.Contains("NOT (u.email_confirmed)", activation, StringComparison.Ordinal);
        Assert.Matches(@"u\.id = @\w+ AND NOT \(u\.email_confirmed\) AND u\.concurrency_stamp = @\w+$", activation.Trim());

        // Lock order (account before token), one decision clock reading plus the store's re-check reading, then the
        // writes in their original order (ADR-015 A4.5).
        Assert.Equal(["INSERT users", "LOCK user_tokens", "CLOCK", "CLOCK", "INSERT user_tokens", "INSERT outbound_messages"], Shape(register));
        Assert.Equal(["LOCK users", "LOCK user_tokens", "CLOCK", "CLOCK", "UPDATE user_tokens", "INSERT outbound_messages"], Shape(resend));
        Assert.Equal(["LOCK users", "LOCK user_tokens", "CLOCK", "CLOCK", "UPDATE user_tokens", "UPDATE users"], Shape(verify));

        var all = register.Concat(resend).Concat(verify).ToList();
        // The executor owns the transaction: EF must not wrap SaveChanges in savepoints (extra round trips on the issuing
        // paths, which widened the enumeration timing gap, and a unique violation must abort the transaction as before).
        Assert.Empty(_savepoints.Savepoints);
        Assert.All(all, c => Assert.DoesNotContain("RETURNING", c, StringComparison.OrdinalIgnoreCase));
        Assert.All(all, c => Assert.DoesNotMatch(@"SELECT\s+\*|\b\w+\.\*", c));
        Assert.All(all.Where(c => c.Contains("password_hash", StringComparison.Ordinal)), c => Assert.Same(activation, c));
        // Statements that are not EF-generated are exactly the inventoried raw SQL (row locks and the database clock).
        Assert.All(all.Where(c => c.Contains("FOR UPDATE", StringComparison.Ordinal) || c.Contains("clock_timestamp", StringComparison.Ordinal)),
            c => Assert.Matches(@"^(SELECT id AS ""Id"", email AS ""Email"", email_confirmed AS ""EmailConfirmed"", locale AS ""Locale"", concurrency_stamp AS ""ConcurrencyStamp""\s+FROM identity\.users WHERE id = @p0\s+FOR UPDATE|SELECT user_id, login_provider, name, value FROM identity\.user_tokens\s+WHERE user_id = @p0 AND login_provider = @p1 AND name = @p2\s+FOR UPDATE|SELECT clock_timestamp\(\) AS ""Value"")$", c.Trim()));

    }

    [Fact]
    public async Task The_activation_predicate_is_null_safe_on_the_concurrency_stamp()
    {
        const string email = "null-stamp@example.test";
        Assert.True((await _h.RegisterAsync(email)).IsSuccess);
        var id = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        await Admin.ExecAsync(db, "UPDATE identity.users SET concurrency_stamp = NULL");

        await _h.InRolledBackTransactionAsync(async services =>
        {
            var accounts = services.GetRequiredService<IAccountStore>();
            var hash = new PasswordHash("AQAAAAIAAYagAAAAEsynthetic");
            Assert.False(await accounts.ActivateAsync(new AccountActivation(id, hash, "Owner", "some-stamp"), TestContext.Current.CancellationToken));
            Assert.True(await accounts.ActivateAsync(new AccountActivation(id, hash, "Owner", null), TestContext.Current.CancellationToken));
        });

        Assert.False(await Admin.ScalarAsync<bool>(db, "SELECT email_confirmed FROM identity.users")); // rolled back
    }

    private async Task<List<string>> RunAsync(string name, Func<Task<DocRelay.BuildingBlocks.Application.Results.Result<Acknowledgement>>> flow)
    {
        _capture.Clear();
        Assert.True((await flow()).IsSuccess, name);
        return [.. _capture.Commands];
    }

    private static string Single(IEnumerable<string> commands, string prefix)
    {
        var statements = commands.SelectMany(static c => c.Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        return Assert.Single(statements);
    }

    /// <summary>The ordered statements of a flow after its unscoped lookups (plain SELECTs without a lock are omitted).</summary>
    private static string[] Shape(IEnumerable<string> commands) =>
        commands.SelectMany(static c => c.Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(static s => s switch
            {
                _ when s.Contains("clock_timestamp()", StringComparison.Ordinal) => "CLOCK",
                _ when s.EndsWith("FOR UPDATE", StringComparison.Ordinal) => "LOCK " + LockedTable().Match(s).Groups[1].Value,
                _ when s.StartsWith("INSERT INTO identity.", StringComparison.Ordinal) => "INSERT " + s["INSERT INTO identity.".Length..].Split(' ')[0],
                _ when s.StartsWith("UPDATE identity.", StringComparison.Ordinal) => "UPDATE " + s["UPDATE identity.".Length..].Split(' ')[0],
                _ => null,
            })
            .OfType<string>()
            .ToArray();

    [GeneratedRegex(@"FROM identity\.(\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex LockedTable();

    private static string[] InsertColumns(string insert) =>
        InsertList().Match(insert).Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);

    private static string[] SetColumns(string update) =>
        SetClause().Matches(update).Select(static m => m.Groups[1].Value).ToArray();

    private static string[] Sorted(IEnumerable<string> values) => [.. values.Order(StringComparer.Ordinal)];

    private static async Task RecordAsync(IEnumerable<(string Flow, List<string> Commands)> flows)
    {
        if (Environment.GetEnvironmentVariable("DOCRELAY_SQL_EVIDENCE") is not { Length: > 0 } path)
        {
            return;
        }

        var lines = flows.SelectMany(static f => new[] { $"## {f.Flow}" }.Concat(f.Commands.Select(static c => c.Trim() + "\n")));
        await File.WriteAllLinesAsync(path, lines, TestContext.Current.CancellationToken);
    }

    [GeneratedRegex(@"^INSERT INTO identity\.\w+ \(([^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex InsertList();

    [GeneratedRegex(@"(?:SET|,)\s+(?:\w+\.)?(\w+) = ", RegexOptions.CultureInvariant)]
    private static partial Regex SetClause();
}
