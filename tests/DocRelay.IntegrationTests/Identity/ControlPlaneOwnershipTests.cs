using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// P1-D.2 (TA rows, control plane): the commit-time ownership check of the control-plane executor. Real PostgreSQL, the
/// real <c>docrelay_control</c> role, an isolated database, the production Identity composition, a pool of one. Work
/// that ends or replaces the executor's transaction behind it is never reported as committed; the caller is told that
/// the effects of the earlier work are unknown. The check runs on commit paths only: the tests with a known-risk trait
/// characterize what it does not cover.
/// </summary>
public sealed class ControlPlaneOwnershipTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly EventCapture _logs = new();
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneOwnershipTests));
        _h = IdentityHarness.Create(db, configure: s =>
        {
            s.AddLogging(b => b.AddProvider(_logs));
            s.Replace(ServiceDescriptor.Singleton(_ => ControlPlaneDataSource.Create(db.ControlConnectionString, DataSourceLimits.Pinned(maxPoolSize: 1))));
        });
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
        _logs.Events.Clear(); // only the events of the test itself count
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

    private sealed record Run(AsyncServiceScope Scope, IControlPlaneTransaction Transaction, IdentityModuleDbContext Context) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start()
    {
        var scope = _h.Services.CreateAsyncScope();
        return new Run(scope, scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>(),
            scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>());
    }

    private async Task WriteStampAsync(IdentityModuleDbContext context, string stamp, CancellationToken ct) =>
        Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, stamp), ct));

    /// <summary>A raw statement on the shared connection, behind the executor and behind EF (the wrong work under test).</summary>
    private static async Task RawAsync(IdentityModuleDbContext context, string sql, CancellationToken ct)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
#pragma warning disable CA2100 // constant test statements
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T> ReadAsync<T>(IdentityModuleDbContext context, FormattableString sql, CancellationToken ct) =>
        (await context.Database.SqlQuery<T>(sql).ToListAsync(ct)).Single();

    private static Task<string> OwnerSettingAsync(IdentityModuleDbContext context, CancellationToken ct) =>
        ReadAsync<string>(context, $"SELECT coalesce(current_setting('app.transaction_owner', true), '') AS \"Value\"", ct);

    private static Task<int> CommitAsync(Run x, ControlPlaneTransactionOptions options, Func<CancellationToken, Task> work) =>
        x.Transaction.ExecuteAsync(options, async ct =>
        {
            await work(ct);
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);

    private void AssertOwnershipViolation(Exception? error, string phase)
    {
        var violation = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("the effects of the earlier work are unknown", violation.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rolled", violation.Message, StringComparison.OrdinalIgnoreCase);
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "OwnershipViolation", LogLevel.Critical);
        Assert.Equal(phase, logged.Fields["Phase"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Empty(_logs.Of(EventCapture.ControlCleanup));
    }

    private async Task AssertNextScopeCommitsAsync(string stamp)
    {
        await using var next = Start();
        Assert.Equal(1, await CommitAsync(next, ControlPlaneTransactionOptions.Unscoped, ct => WriteStampAsync(next.Context, stamp, ct)));
        Assert.Equal(stamp, await StampAsync());
    }

    public static TheoryData<bool> Scopes => [true, false]; // user-scoped, unscoped

    private ControlPlaneTransactionOptions Options(bool userScoped) =>
        userScoped ? ControlPlaneTransactionOptions.ForUser(_account) : ControlPlaneTransactionOptions.Unscoped;

    // ---- TA-09, TA-13: the token -----------------------------------------------------------------------------------------

    /// <summary>A transaction that may commit stores its token when it begins: together with the user for a user-scoped
    /// one (no statement of its own), alone for an unscoped one. A rollback-only transaction stores none and sends no
    /// statement. Nothing of the token is left on the connection for its next user.</summary>
    [Fact]
    public async Task The_token_is_stored_at_begin_for_transactions_that_may_commit_and_is_gone_afterwards()
    {
        var (scoped, scopedUser, unscoped, rollbackOnly) = ("", "", "", "none");
        var (first, last) = (0, 0);
        await using (var x = Start())
        {
            Assert.Equal(1, await CommitAsync(x, ControlPlaneTransactionOptions.ForUser(_account), async ct =>
            {
                scoped = await OwnerSettingAsync(x.Context, ct);
                scopedUser = await SettingProbe.UserSettingAsync(x.Context, ct);
                first = await ReadAsync<int>(x.Context, $"SELECT pg_backend_pid() AS \"Value\"", ct);
                await WriteStampAsync(x.Context, "owned", ct);
            }));
            Assert.Equal(1, await CommitAsync(x, ControlPlaneTransactionOptions.Unscoped, async ct => unscoped = await OwnerSettingAsync(x.Context, ct)));
            Assert.Equal(2, await x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
            {
                rollbackOnly = await OwnerSettingAsync(x.Context, ct);
                last = await ReadAsync<int>(x.Context, $"SELECT pg_backend_pid() AS \"Value\"", ct);
                return TransactionOutcome.Rollback(2);
            }, Ct));
        }

        Assert.Matches("^[0-9a-f]{32}$", scoped);
        Assert.Equal(_account.ToString(), scopedUser);
        Assert.Matches("^[0-9a-f]{32}$", unscoped);
        Assert.NotEqual(scoped, unscoped); // a fresh token per transaction
        Assert.Equal("", rollbackOnly); // no token, and nothing left of the earlier transactions on the same backend
        Assert.Equal(first, last);
        Assert.Equal("owned", await StampAsync());
        Assert.Empty(_logs.Of(EventCapture.ControlOutcome));
    }

    /// <summary>TA-14: neither the token nor the probe makes a read-only transaction allocate a transaction id.</summary>
    [Fact]
    public async Task The_token_and_the_probe_allocate_no_transaction_id()
    {
        await using var x = Start();

        Assert.Equal(1, await CommitAsync(x, ControlPlaneTransactionOptions.ForUser(_account), async ct =>
            Assert.True(await ReadAsync<bool>(x.Context, $"SELECT pg_current_xact_id_if_assigned() IS NULL AS \"Value\"", ct))));

        Assert.Empty(_logs.Of(EventCapture.ControlOutcome));
    }

    /// <summary>TA-11: a rollback-only transaction can never commit: a commit outcome is a contract violation, rolled
    /// back like any exception of the work (no outcome event).</summary>
    [Fact]
    public async Task A_rollback_only_transaction_refuses_a_commit_outcome()
    {
        await using var x = Start();
        var before = await StampAsync();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => CommitAsync(x, ControlPlaneTransactionOptions.UnscopedRollbackOnly,
            ct => WriteStampAsync(x.Context, "never-committed", ct)));

        Assert.Contains("rollback-only", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await StampAsync());
        Assert.Empty(_logs.Of(EventCapture.ControlOutcome));
        await AssertNextScopeCommitsAsync("after-rollback-only");
    }

    // ---- TA-07, TA-08, TA-10, TA-12, TA-17: a transaction replaced behind the executor ------------------------------------

    /// <summary>TA-07 and TA-10: the former false success, for a user-scoped and for an unscoped transaction. The work's
    /// write is rolled back behind the executor and a new, empty transaction is begun; the commit is refused.</summary>
    [Theory]
    [MemberData(nameof(Scopes))]
    public async Task A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation(bool userScoped)
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, Options(userScoped), async ct =>
        {
            await WriteStampAsync(x.Context, "replaced-after-rollback", ct);
            await RawAsync(x.Context, "ROLLBACK", ct);
            await RawAsync(x.Context, "BEGIN", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync("after-replaced-by-rollback");
    }

    /// <summary>TA-08: a premature COMMIT makes the earlier write durable; the executor cannot undo that, and says so.</summary>
    [Theory]
    [MemberData(nameof(Scopes))]
    public async Task A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable(bool userScoped)
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, Options(userScoped), async ct =>
        {
            await WriteStampAsync(x.Context, "durable-before-premature-commit", ct);
            await RawAsync(x.Context, "COMMIT", ct);
            await RawAsync(x.Context, "BEGIN", ct);
            await WriteStampAsync(x.Context, "after-premature-commit", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal("durable-before-premature-commit", await StampAsync()); // unknown to the executor, durable in fact
    }

    /// <summary>TA-12: the same through the provider's API on the shared connection.</summary>
    [Fact]
    public async Task A_transaction_replaced_through_the_provider_api_is_an_ownership_violation()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            await WriteStampAsync(x.Context, "replaced-through-the-provider", ct);
            await x.Context.Database.CurrentTransaction!.GetDbTransaction().RollbackAsync(ct);
            await ((NpgsqlConnection)x.Context.Database.GetDbConnection()).BeginTransactionAsync(ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(before, await StampAsync());
    }

    /// <summary>TA-17: a session reset removes the token (and the user); nothing of this commit is applied.</summary>
    [Fact]
    public async Task A_session_reset_in_the_work_is_an_ownership_violation()
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            await WriteStampAsync(x.Context, "before-reset-all", ct);
            await RawAsync(x.Context, "RESET ALL", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync("after-reset-all");
    }

    // ---- TA-21, TA-23: found on a path that does not send the commit -----------------------------------------------------

    /// <summary>TA-21: the work asks for a rollback, but its transaction was already committed behind the executor. The
    /// provider refuses the rollback on the open connection; the caller gets the violation, not the value.</summary>
    [Fact]
    public async Task A_rollback_outcome_after_a_premature_commit_is_an_ownership_violation_not_the_value()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "committed-then-rollback-outcome", ct);
            await RawAsync(x.Context, "COMMIT", ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        AssertOwnershipViolation(error, "before commit");
        Assert.Equal("committed-then-rollback-outcome", await StampAsync());
        await AssertNextScopeCommitsAsync("after-premature-commit-and-rollback-outcome");
    }

    /// <summary>TA-21, the exception path: the work throws after its transaction was already committed behind the
    /// executor. The caller keeps the work's own exception; the rollback the provider refused is reported as an ownership
    /// violation, and the earlier write is durable.</summary>
    [Fact]
    public async Task An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync<int>(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "committed-then-exception", ct);
            await RawAsync(x.Context, "COMMIT", ct);
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.IsType<TimeZoneNotFoundException>(error);
        var logged = _logs.SingleOutcome(EventCapture.ControlOutcome, "OwnershipViolation", LogLevel.Critical);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal("unconfirmed", logged.Fields["Rollback"]);
        Assert.Equal("committed-then-exception", await StampAsync());
        await AssertNextScopeCommitsAsync("after-premature-commit-and-exception");
    }

    /// <summary>TA-21 for a rollback-only transaction: it stores no token and never sends a commit, but a rollback the
    /// provider refuses is still an ownership violation, and the write committed behind the executor is durable.</summary>
    [Fact]
    public async Task A_rollback_only_transaction_committed_behind_the_executor_is_an_ownership_violation()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.UnscopedRollbackOnly, async ct =>
        {
            await WriteStampAsync(x.Context, "rollback-only-committed-behind", ct);
            await RawAsync(x.Context, "COMMIT", ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        AssertOwnershipViolation(error, "before commit");
        Assert.Equal("rollback-only-committed-behind", await StampAsync());
        await AssertNextScopeCommitsAsync("after-rollback-only-violation");
    }

    /// <summary>TA-23: work that closes the shared connection, or closes and reopens it, never gets its value back.</summary>
    [Theory]
    [InlineData(false, "ConnectionLossBeforeCommit")]
    [InlineData(true, "OwnershipViolation")]
    public async Task Work_that_closes_the_shared_connection_is_never_reported_as_committed(bool reopen, string outcome)
    {
        await using var x = Start();
        var before = await StampAsync();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, reopen ? "closed-and-reopened" : "closed", ct);
            var connection = x.Context.Database.GetDbConnection();
            await connection.CloseAsync();
            if (reopen)
            {
                await connection.OpenAsync(ct);
            }
        }));

        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(outcome, Assert.Single(_logs.Of(EventCapture.ControlOutcome)).Fields["Outcome"]);
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync(reopen ? "after-closed-and-reopened" : "after-closed");
    }

    // ---- TA-20, TA-22: what the commit-time check does not cover (recorded limitations) -----------------------------------

    /// <summary>
    /// TA-20, a <b>characterization of an accepted limitation</b> (ADR-015 A4.6, development only): after a premature
    /// COMMIT and BEGIN, a path that does not commit is not detected. The refusal, the value or the exception is what the
    /// caller gets, and the earlier write stays durable.
    /// </summary>
    [Theory]
    [Trait("Category", "KnownRisk-NonCommitPathOwnership")]
    [InlineData("swallowed failure")]
    [InlineData("rollback outcome")]
    [InlineData("exception")]
    public async Task Known_risk_a_premature_commit_followed_by_a_path_that_does_not_commit_is_not_detected(string path)
    {
        await using var x = Start();
        var stamp = $"premature-commit-then-{path.Replace(' ', '-')}";

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, stamp, ct);
            await RawAsync(x.Context, "COMMIT", ct);
            await RawAsync(x.Context, "BEGIN", ct);
            switch (path)
            {
                case "swallowed failure":
                    await Record.ExceptionAsync(() => RawAsync(x.Context, "SELECT 1 / 0", ct));
                    return TransactionOutcome.Commit(5);
                case "rollback outcome":
                    return TransactionOutcome.Rollback(5);
                default:
                    throw new TimeZoneNotFoundException("original");
            }
        }, Ct));

        switch (path)
        {
            case "swallowed failure":
                Assert.Contains("it cannot commit", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
                break;
            case "rollback outcome":
                Assert.Null(error);
                break;
            default:
                Assert.IsType<TimeZoneNotFoundException>(error);
                break;
        }

        Assert.DoesNotContain(_logs.Of(EventCapture.ControlOutcome), e => e.Fields["Outcome"] == "OwnershipViolation");
        Assert.Equal(stamp, await StampAsync()); // durable, although the caller saw a refusal, a rollback or an exception
    }

    /// <summary>
    /// TA-22, a <b>characterization of an accepted limitation</b>: a savepoint rollback behind the executor is not
    /// detected (the token is set before any savepoint and survives it). The commit succeeds without the rolled-back
    /// part. Production code has no savepoint call or statement (architecture tests).
    /// </summary>
    [Fact]
    [Trait("Category", "KnownRisk-SavepointRollback")]
    public async Task Known_risk_a_savepoint_rollback_behind_the_executor_is_not_detected()
    {
        await using var x = Start();

        Assert.Equal(1, await CommitAsync(x, ControlPlaneTransactionOptions.ForUser(_account), async ct =>
        {
            await WriteStampAsync(x.Context, "kept-before-savepoint", ct);
            await RawAsync(x.Context, "SAVEPOINT behind", ct);
            await WriteStampAsync(x.Context, "lost-after-savepoint", ct);
            await RawAsync(x.Context, "ROLLBACK TO SAVEPOINT behind", ct);
        }));

        Assert.Equal("kept-before-savepoint", await StampAsync());
        Assert.Empty(_logs.Of(EventCapture.ControlOutcome));
    }

    // ---- TB-14 in its approved shape: a command in flight on a second flow at the commit ----------------------------------

    /// <summary>
    /// The work leaves a command running on the shared connection without awaiting it and returns a commit outcome (the
    /// programming contract forbids this). The provider refuses the commit batch while that command is in progress: the
    /// unknown class, never a success. The executor ends within a bound although its disposal meets the running command
    /// (verified on PostgreSQL: about half a minute with the pinned limits), nothing is committed, and the next scope
    /// works.
    /// </summary>
    [Fact]
    public async Task A_command_in_flight_on_a_second_flow_at_the_commit_ends_bounded_and_is_never_a_success()
    {
        await using var x = Start();
        var before = await StampAsync();
        Task<int>? unawaited = null;

        var error = await Record.ExceptionAsync(() => x.Transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            await WriteStampAsync(x.Context, "command-in-flight", ct);
            var connection = (NpgsqlConnection)x.Context.Database.GetDbConnection();
            var command = new NpgsqlCommand("SELECT pg_sleep(3)", connection, (NpgsqlTransaction)x.Context.Database.CurrentTransaction!.GetDbTransaction());
            unawaited = command.ExecuteNonQueryAsync(CancellationToken.None); // the wrong work under test: never awaited
            return TransactionOutcome.Commit(1);
        }, Ct).WaitAsync(TimeSpan.FromSeconds(120), Ct));

        Assert.IsType<NpgsqlOperationInProgressException>(error); // the provider's refusal within the bound, not a timeout of the test
        Assert.Equal("Unknown", Assert.Single(_logs.Of(EventCapture.ControlOutcome)).Fields["Outcome"]);
        await Record.ExceptionAsync(() => unawaited!.WaitAsync(TimeSpan.FromSeconds(60), Ct)); // let the abandoned command end
        Assert.Equal(before, await StampAsync());
        await AssertNextScopeCommitsAsync("after-command-in-flight");
    }
}
