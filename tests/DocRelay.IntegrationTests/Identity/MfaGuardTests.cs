using System.Net;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Application.Mfa;
using DocRelay.Identity.Domain.Mfa;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// GR-1 behaviour (I04 design §5.2, A11.5): the monotonic guards refuse, for the restricted <c>docrelay_control</c> role
/// itself, every write that would rewind replay, attempt, terminal or budget state, and allow the legitimate transitions
/// (a new budget window after 24 hours, re-enrolment). Each attempt runs in its own rolled-back transaction.
/// </summary>
public sealed class MfaGuardTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string BudgetReset = "a budget cannot be reset within its window";
    private MfaTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(MfaGuardTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs the statements as <c>docrelay_control</c> and rolls back; the guard's message, or null when all succeeded.</summary>
    private async Task<string?> AsControlAsync(Guid userId, params string[] statements)
    {
        await using var connection = new NpgsqlConnection(_kit.Db.ControlConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        try
        {
            foreach (var sql in statements)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.Add(new NpgsqlParameter { Value = userId });
                Assert.True(await command.ExecuteNonQueryAsync(Ct) >= 1, "every statement must touch a row: " + sql);
            }

            return null;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.CheckViolation)
        {
            return e.MessageText;
        }
        finally
        {
            await transaction.RollbackAsync(Ct);
        }
    }

    [Fact]
    public async Task GR_1_the_guards_refuse_rewinds_and_allow_the_legitimate_transitions()
    {
        var enrolled = await _kit.EnrolledAsync(); // a consumed setup and setup grant, ten codes, an authenticator with a step
        var (browser, challenge) = await _kit.ChallengedAsync(enrolled.Email);
        using (var wrong = await MfaTestKit.VerifyAsync(browser, challenge, "000000")) // one attempt, one TOTP budget failure
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        var user = await _kit.UserIdAsync(enrolled.Email);

        // Replay record: never backwards on an active authenticator; re-enrolment (disabled → enabled) may restart it.
        Assert.Contains("last_used_step cannot decrease", await AsControlAsync(user,
            "UPDATE identity.mfa_authenticators SET last_used_step = last_used_step - 1 WHERE user_id = $1"));
        Assert.Null(await AsControlAsync(user,
            "UPDATE identity.mfa_authenticators SET disabled_at = clock_timestamp() WHERE user_id = $1",
            "UPDATE identity.mfa_authenticators SET disabled_at = NULL, last_used_step = 0 WHERE user_id = $1"));

        // Terminal timestamps: never cleared, never changed once set.
        Assert.Contains("consumed_at is terminal", await AsControlAsync(user,
            "UPDATE identity.mfa_setups SET consumed_at = NULL WHERE user_id = $1 AND consumed_at IS NOT NULL"));
        Assert.Contains("consumed_at is terminal", await AsControlAsync(user,
            "UPDATE identity.step_up_grants SET consumed_at = NULL WHERE user_id = $1 AND consumed_at IS NOT NULL"));
        Assert.Contains("consumed_at is terminal", await AsControlAsync(user,
            "UPDATE identity.step_up_grants SET consumed_at = consumed_at + interval '1 second' WHERE user_id = $1 AND consumed_at IS NOT NULL"));
        Assert.Contains("used_at is terminal", await AsControlAsync(user,
            "UPDATE identity.mfa_recovery_codes SET used_at = clock_timestamp() WHERE user_id = $1",
            "UPDATE identity.mfa_recovery_codes SET used_at = NULL WHERE user_id = $1"));

        // Attempts never decrease.
        Assert.Contains("failed_attempts cannot decrease", await AsControlAsync(user,
            "UPDATE identity.mfa_challenges SET failed_attempts = failed_attempts - 1 WHERE user_id = $1 AND failed_attempts > 0"));

        // Budgets: only the window's end resets one (review finding: a 1 µs window move or a bare cooldown clear did).
        const string Budget = "UPDATE identity.mfa_failure_budgets SET {0} WHERE user_id = $1 AND factor = 'totp'";
        const string Spent = "failures = 5, cooldown_until = clock_timestamp() + interval '15 minutes'";
        Assert.Contains(BudgetReset, await AsControlAsync(user, string.Format(null, Budget, Spent), string.Format(null, Budget, "failures = 4")));
        Assert.Contains(BudgetReset, await AsControlAsync(user, string.Format(null, Budget, Spent),
            string.Format(null, Budget, "window_started_at = window_started_at + interval '1 microsecond', failures = 1, cooldown_until = NULL")));
        Assert.Contains(BudgetReset, await AsControlAsync(user, string.Format(null, Budget, Spent), string.Format(null, Budget, "cooldown_until = NULL")));
        Assert.Contains(BudgetReset, await AsControlAsync(user, string.Format(null, Budget, "window_started_at = window_started_at - interval '1 second'")));
        Assert.Contains(BudgetReset, await AsControlAsync(user,
            string.Format(null, Budget, "window_started_at = window_started_at + interval '24 hours', failures = 4")));
        Assert.Null(await AsControlAsync(user, string.Format(null, Budget, Spent))); // a further failure with its cooldown
        Assert.Null(await AsControlAsync(user, string.Format(null, Budget, Spent),
            string.Format(null, Budget, "window_started_at = window_started_at + interval '24 hours', failures = 1, cooldown_until = NULL")));
    }
}

/// <summary>
/// SU-8 (I04 design §5.10, A11.4) at the store, with a test-only resource-scoped action added to the action table: an
/// omitted resource is refused before any data access, a resource is refused for a resource-free action, and the
/// consumption of a scoped grant compares the resource exactly (never a NULL-tolerant comparison).
/// </summary>
public sealed class MfaScopedGrantTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Scoped = "test.scoped";
    private readonly CommandCapture _capture = new();
    private MfaTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await MfaTestKit.CreateAsync(fixture, nameof(MfaScopedGrantTests), services =>
    {
        services.Replace(ServiceDescriptor.Singleton(new StepUpActions(
        [
            new(StepUpActions.MfaSetup, FactorAtStepUp: true, StepUpResource.Forbidden),
            new(StepUpActions.MfaDisable, FactorAtStepUp: false, StepUpResource.Forbidden),
            new(Scoped, FactorAtStepUp: false, StepUpResource.Required),
        ])));
        services.ConfigureDbContext<IdentityModuleDbContext>(options => options.AddInterceptors(_capture));
    });

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    [Fact]
    public async Task SU_8_a_scoped_grant_needs_its_resource_and_matches_it_exactly()
    {
        var (email, _) = await _kit.SignedInAsync();
        var userId = await _kit.UserIdAsync(email);
        var session = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT id FROM identity.sessions WHERE user_id = $1 AND revoked_at IS NULL", userId);
        await using var scope = _kit.Host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IMfaStore>();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var now = await _kit.NowAsync();

        async Task<bool> ConsumeAsync(GrantKey key) => await transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
        {
            var account = (await store.FindAccountAsync(userId, ct))!;
            return TransactionOutcome.Rollback(await store.ConsumeGrantAsync(key, SessionValidity.For(account, now), ct));
        }, TestContext.Current.CancellationToken);

        _capture.Clear();
        await Assert.ThrowsAsync<ArgumentException>(() => ConsumeAsync(new(session, Scoped, null)));
        await Assert.ThrowsAsync<ArgumentException>(() => ConsumeAsync(new(session, Scoped, Guid.Empty)));
        await Assert.ThrowsAsync<ArgumentException>(() => ConsumeAsync(new(session, StepUpActions.MfaDisable, Guid.CreateVersion7())));
        Assert.DoesNotContain(_capture.Commands, static c => c.Contains("step_up_grants", StringComparison.Ordinal)); // refused before data access

        Assert.False(await ConsumeAsync(new(session, Scoped, Guid.CreateVersion7()))); // no grant exists: zero rows
        var consume = Assert.Single(_capture.Commands, static c => c.StartsWith("UPDATE identity.step_up_grants", StringComparison.Ordinal));
        Assert.Contains(".resource_id = @", consume, StringComparison.Ordinal);
        Assert.DoesNotContain("resource_id IS NULL", consume, StringComparison.Ordinal);
        Assert.DoesNotContain("IS NOT DISTINCT FROM", consume, StringComparison.Ordinal);
    }
}
