using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-D.2 (TA rows, tenant): the commit-time ownership check of the tenant executor. Real PostgreSQL, the real
/// <c>docrelay_app</c> role, an isolated database, a pool of one. Work that ends or replaces the executor's transaction
/// behind it is never reported as committed; the caller is told that the effects of the earlier work are unknown. The
/// check runs on commit paths only: the tests with a known-risk trait characterize what it does not cover.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class TenantOwnershipTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly EventCapture _logs = new();
    private readonly Guid _wa = Guid.CreateVersion7();
    private IsolatedDatabase db = null!;
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantOwnershipTests));
        _h = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1, configureApi: s => s.AddLogging(b => b.AddProvider(_logs)));
        await _h.SeedWorkspaceAsync(_wa);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    private sealed record Run(AsyncServiceScope Scope, ITenantUnitOfWork Executor, ProbeDbContext Probe, MessagingDbContext Messaging) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private Run Start()
    {
        var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var p = scope.ServiceProvider;
        return new Run(scope, p.GetRequiredService<ITenantUnitOfWork>(), p.GetRequiredService<ProbeDbContext>(), p.GetRequiredService<MessagingDbContext>());
    }

    private Task WriteAsync(ProbeDbContext probe, string name, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(async c =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = name });
            await probe.SaveChangesAsync(c);
        }, ct);

    /// <summary>
    /// A raw statement on the shared connection, behind the executor and behind EF (the wrong work under test). It
    /// carries no transaction object: the provider refuses to attach one that a raw ROLLBACK or COMMIT just ended.
    /// </summary>
    private static async Task RawAsync(ProbeDbContext probe, string sql, CancellationToken ct)
    {
        await using var command = probe.Database.GetDbConnection().CreateCommand();
#pragma warning disable CA2100 // constant test statements
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Task<string> OwnerSettingAsync(ProbeDbContext probe, CancellationToken ct) =>
        probe.ExecuteInTenantTransactionAsync(c => probe.Database
            .SqlQuery<string>($"SELECT coalesce(current_setting('app.transaction_owner', true), '') AS \"Value\"").SingleAsync(c), ct);

    /// <summary>A second context adopts the transaction: it sends the scope statement again, without the token.</summary>
    private static Task AdoptAsync(MessagingDbContext messaging, CancellationToken ct) =>
        messaging.ExecuteInTenantTransactionAsync(c => messaging.Jobs.CountAsync(c), ct);

    private static Task<int> CommitAsync(Run x, Func<CancellationToken, Task> work) => x.Executor.ExecuteAsync(async ct =>
    {
        await work(ct);
        return TransactionOutcome.Commit(1);
    }, Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);

    private void AssertOwnershipViolation(Exception? error, string phase)
    {
        var violation = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("the effects of the earlier work are unknown", violation.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("rolled", violation.Message, StringComparison.OrdinalIgnoreCase);
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "OwnershipViolation", LogLevel.Critical);
        Assert.Equal(phase, logged.Fields["Phase"]);
        Assert.Equal("open", logged.Fields["Session"]);
        Assert.Empty(_logs.Of(EventCapture.TenantCleanup));
    }

    private async Task AssertNextScopeCommitsAsync(string name)
    {
        await using var next = Start();
        Assert.Equal(1, await CommitAsync(next, ct => WriteAsync(next.Probe, name, ct)));
        Assert.Equal(1L, await Parents(name));
    }

    // ---- TA-01, TA-13, TA-19: the token ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_token_is_stored_by_the_first_scope_statement_kept_by_later_adoptions_and_gone_after_the_transaction()
    {
        var first = "";
        var afterSecondAdoption = "";
        await using (var x = Start())
        {
            Assert.Equal(1, await CommitAsync(x, async ct =>
            {
                await WriteAsync(x.Probe, "owned", ct);
                first = await OwnerSettingAsync(x.Probe, ct);
                await AdoptAsync(x.Messaging, ct);
                afterSecondAdoption = await OwnerSettingAsync(x.Probe, ct);
            }));
        }

        Assert.Matches("^[0-9a-f]{32}$", first); // a random token, stored without a statement of its own
        Assert.Equal(first, afterSecondAdoption); // a later adoption never stores it again
        Assert.Equal(1L, await Parents("owned"));
        Assert.Empty(_logs.Of(EventCapture.TenantOutcome));

        // The same backend, reused from the pool of one: nothing of the token is left for its next user.
        await using var reused = await _h.Api.GetRequiredService<RuntimeDataSource>().DataSource.OpenConnectionAsync(Ct);
        await using var read = new NpgsqlCommand("SELECT coalesce(current_setting('app.transaction_owner', true), '')", reused);
        Assert.Equal("", (string)(await read.ExecuteScalarAsync(Ct))!);
    }

    /// <summary>TA-19: a transaction no context adopted sent no statement, so it carries no token and commits with the
    /// plain probe, also on a backend whose previous transaction had one.</summary>
    [Fact]
    public async Task A_transaction_no_context_adopted_commits_without_a_token()
    {
        await using var x = Start();
        Assert.Equal(1, await CommitAsync(x, ct => WriteAsync(x.Probe, "earlier-with-token", ct)));

        Assert.Equal(7, await x.Executor.ExecuteAsync(_ => Task.FromResult(TransactionOutcome.Commit(7)), Ct));

        Assert.Empty(_logs.Of(EventCapture.TenantOutcome));
    }

    /// <summary>TA-14: neither the token nor the probe makes a read-only transaction allocate a transaction id.</summary>
    [Fact]
    public async Task The_token_and_the_probe_allocate_no_transaction_id()
    {
        await using var x = Start();
        Assert.Equal(1, await CommitAsync(x, async ct => Assert.True(await x.Probe.ExecuteInTenantTransactionAsync(
            c => x.Probe.Database.SqlQuery<bool>($"SELECT pg_current_xact_id_if_assigned() IS NULL AS \"Value\"").SingleAsync(c), ct))));

        // The production statements themselves, as the real role: the id is still unassigned after the probe ran.
        await using var source = RuntimeDataSource.Create(db.RuntimeConnectionString);
        await using var connection = await source.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        const string token = "0123456789abcdef0123456789abcdef";
        foreach (var sql in new[] { TransactionOwnership.EstablishSql, TransactionOwnership.ProbeSql })
        {
#pragma warning disable CA2100 // production constants
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            command.Parameters.Add(new NpgsqlParameter { Value = token });
            await command.ExecuteNonQueryAsync(Ct);
        }

        await using (var unassigned = new NpgsqlCommand("SELECT pg_current_xact_id_if_assigned() IS NULL", connection, transaction))
        {
            Assert.True((bool)(await unassigned.ExecuteScalarAsync(Ct))!);
        }

        // The token ends with its transaction, on the same connection and without any pool reset: a replacement
        // transaction begun after a premature COMMIT can never inherit it.
        await transaction.CommitAsync(Ct);
        await using var after = new NpgsqlCommand("SELECT coalesce(current_setting('app.transaction_owner', true), '')", connection);
        Assert.Equal("", (string)(await after.ExecuteScalarAsync(Ct))!);
    }

    /// <summary>TA-24: an EF-native transaction outside the executor is scoped as before and carries no token.</summary>
    [Fact]
    public async Task An_ef_native_transaction_carries_no_token()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await using (var native = await probe.Database.BeginTransactionAsync(Ct))
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "native" });
            await probe.SaveChangesAsync(Ct);
            Assert.Equal("", await probe.Database.SqlQuery<string>($"SELECT coalesce(current_setting('app.transaction_owner', true), '') AS \"Value\"").SingleAsync(Ct));
            await native.CommitAsync(Ct);
        }

        Assert.Equal(1L, await Parents("native"));
    }

    // ---- TA-02, TA-03, TA-04, TA-12, TA-17, TA-25: a transaction replaced behind the executor ------------------------------

    /// <summary>TA-02: the former false success. The work's write is rolled back behind the executor and a new, empty
    /// transaction is begun; the commit is refused instead of being reported.</summary>
    [Fact]
    public async Task A_transaction_replaced_by_a_raw_rollback_and_begin_is_an_ownership_violation()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "replaced-after-rollback", ct);
            await RawAsync(x.Probe, "ROLLBACK", ct);
            await RawAsync(x.Probe, "BEGIN", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(0L, await Parents("replaced-after-rollback"));
        await AssertNextScopeCommitsAsync("after-replaced-by-rollback");
    }

    /// <summary>TA-03: a second context that adopts the replacement transaction restores the scope but not the token, so
    /// the replacement is still not committed.</summary>
    [Fact]
    public async Task A_later_adoption_never_gives_a_replacement_transaction_the_token()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "before-replacement", ct);
            await RawAsync(x.Probe, "ROLLBACK", ct);
            await RawAsync(x.Probe, "BEGIN", ct);
            await AdoptAsync(x.Messaging, ct); // restores the workspace scope in the replacement
            await WriteAsync(x.Probe, "in-replacement", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(0L, await Parents("before-replacement"));
        Assert.Equal(0L, await Parents("in-replacement"));
    }

    /// <summary>TA-04: a premature COMMIT makes the earlier write durable; the executor cannot undo that, and says so.</summary>
    [Fact]
    public async Task A_transaction_replaced_by_a_raw_commit_and_begin_is_an_ownership_violation_and_the_earlier_write_is_durable()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "durable-before-premature-commit", ct);
            await RawAsync(x.Probe, "COMMIT", ct);
            await RawAsync(x.Probe, "BEGIN", ct);
            await AdoptAsync(x.Messaging, ct);
            await WriteAsync(x.Probe, "after-premature-commit", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(1L, await Parents("durable-before-premature-commit")); // unknown to the executor, durable in fact
        Assert.Equal(0L, await Parents("after-premature-commit"));
    }

    /// <summary>TA-12: the same through the provider's API on the shared connection.</summary>
    [Fact]
    public async Task A_transaction_replaced_through_the_provider_api_is_an_ownership_violation()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "replaced-through-the-provider", ct);
            await x.Probe.Database.CurrentTransaction!.GetDbTransaction().RollbackAsync(ct);
            await ((NpgsqlConnection)x.Probe.Database.GetDbConnection()).BeginTransactionAsync(ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(0L, await Parents("replaced-through-the-provider"));
    }

    /// <summary>TA-17: a session reset removes the token (and the scope); nothing of this commit is applied.</summary>
    [Fact]
    public async Task A_session_reset_in_the_work_is_an_ownership_violation()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, "before-reset-all", ct);
            await RawAsync(x.Probe, "RESET ALL", ct);
        }));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(0L, await Parents("before-reset-all"));
        await AssertNextScopeCommitsAsync("after-reset-all");
    }

    /// <summary>TA-25: the standalone transaction of a context runs the same lifecycle and the same check.</summary>
    [Fact]
    public async Task The_standalone_path_refuses_a_replaced_transaction_too()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var error = await Record.ExceptionAsync(() => probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "standalone-replaced" });
            await probe.SaveChangesAsync(ct);
            await RawAsync(probe, "ROLLBACK", ct);
            await RawAsync(probe, "BEGIN", ct);
        }, Ct));

        AssertOwnershipViolation(error, "commit execution");
        Assert.Equal(0L, await Parents("standalone-replaced"));
    }

    // ---- TA-21, TA-23: found on a path that does not send the commit -----------------------------------------------------

    /// <summary>TA-21: the work asks for a rollback, but its transaction was already committed behind the executor. The
    /// provider refuses the rollback on the open connection; the caller gets the violation, not the value.</summary>
    [Fact]
    public async Task A_rollback_outcome_after_a_premature_commit_is_an_ownership_violation_not_the_value()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, "committed-then-rollback-outcome", ct);
            await RawAsync(x.Probe, "COMMIT", ct);
            return TransactionOutcome.Rollback(5);
        }, Ct));

        AssertOwnershipViolation(error, "before commit");
        Assert.Equal(1L, await Parents("committed-then-rollback-outcome"));
        await AssertNextScopeCommitsAsync("after-premature-commit-and-rollback-outcome");
    }

    /// <summary>TA-21, the exception path: the work throws after its transaction was already committed behind the
    /// executor. The caller keeps the work's own exception; the rollback the provider refused is reported as an ownership
    /// violation, and the earlier write is durable.</summary>
    [Fact]
    public async Task An_exception_after_a_premature_commit_keeps_the_exception_and_reports_the_violation()
    {
        await using var x = Start();

        var error = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync<int>(async ct =>
        {
            await WriteAsync(x.Probe, "committed-then-exception", ct);
            await RawAsync(x.Probe, "COMMIT", ct);
            throw new TimeZoneNotFoundException("original");
        }, Ct));

        Assert.IsType<TimeZoneNotFoundException>(error);
        var logged = _logs.SingleOutcome(EventCapture.TenantOutcome, "OwnershipViolation", LogLevel.Critical);
        Assert.Equal("before commit", logged.Fields["Phase"]);
        Assert.Equal("unconfirmed", logged.Fields["Rollback"]);
        Assert.Equal(1L, await Parents("committed-then-exception"));
        await AssertNextScopeCommitsAsync("after-premature-commit-and-exception");
    }

    /// <summary>
    /// A context whose interceptor does not know the executor would join the transaction without storing the ownership
    /// token (a composition defect; the production registration always passes the executor). Its join is refused before
    /// its work runs, and the transaction cannot commit any more, also when a correctly wired context joins afterwards
    /// (which would otherwise store the token in whatever transaction is current by then).
    /// </summary>
    [Fact]
    public async Task A_context_that_would_join_without_the_ownership_token_is_refused_and_the_transaction_cannot_commit()
    {
        var logs = new EventCapture();
        await using var h = MessagingHarness.Create(db, runtime: csb => csb.MaxPoolSize = 1, configureApi: s =>
        {
            s.AddLogging(b => b.AddProvider(logs));
            s.RemoveAll<IDbContextOptionsConfiguration<ProbeDbContext>>();
            s.ConfigureDbContext<ProbeDbContext>((sp, options) => options
                .UseModuleNpgsql(sp.GetRequiredService<RuntimeDataSource>().DataSource, ProbeDbContext.SchemaName)
                .AddInterceptors(new TenantScopeInterceptor(sp.GetRequiredService<IWorkspaceScope>())));
        });
        await using var scope = h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var executor = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var messaging = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        Exception? join = null;

        var error = await Record.ExceptionAsync(() => executor.ExecuteAsync(async ct =>
        {
            join = await Record.ExceptionAsync(() => WriteAsync(probe, "joined-without-token", ct));
            await Record.ExceptionAsync(() => AdoptAsync(messaging, ct)); // a correctly wired context, afterwards
            return TransactionOutcome.Commit(5);
        }, Ct));

        Assert.Contains("without storing its ownership token", Assert.IsType<InvalidOperationException>(join).Message, StringComparison.Ordinal);
        Assert.Contains("did not commit it", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        var logged = logs.SingleOutcome(EventCapture.TenantOutcome, "AbortedRefusal", LogLevel.Warning);
        Assert.Equal("confirmed", logged.Fields["Rollback"]);
        Assert.Equal(0L, await Parents("joined-without-token"));
    }

    /// <summary>TA-23: work that closes the shared connection, or closes and reopens it, never gets its value back.</summary>
    [Theory]
    [InlineData(false, "ConnectionLossBeforeCommit")]
    [InlineData(true, "OwnershipViolation")]
    public async Task Work_that_closes_the_shared_connection_is_never_reported_as_committed(bool reopen, string outcome)
    {
        await using var x = Start();
        var name = reopen ? "closed-and-reopened" : "closed";

        var error = await Record.ExceptionAsync(() => CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, name, ct);
            var connection = x.Probe.Database.GetDbConnection();
            await connection.CloseAsync();
            if (reopen)
            {
                await connection.OpenAsync(ct);
            }
        }));

        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(outcome, Assert.Single(_logs.Of(EventCapture.TenantOutcome)).Fields["Outcome"]);
        Assert.Equal(0L, await Parents(name));
        await AssertNextScopeCommitsAsync(reopen ? "after-closed-and-reopened" : "after-closed");
    }

    // ---- TA-20, TA-22: what the commit-time check does not cover (recorded limitations) -----------------------------------

    /// <summary>
    /// TA-20, a <b>characterization of an accepted limitation</b> (ADR-015 A4.6, development only): after a premature
    /// COMMIT and BEGIN, a path that does not commit is not detected. The refusal, the value or the exception is what the
    /// caller gets, and the earlier write stays durable. No message claims that all work was rolled back.
    /// </summary>
    [Theory]
    [Trait("Category", "KnownRisk-NonCommitPathOwnership")]
    [InlineData("swallowed failure")]
    [InlineData("rollback outcome")]
    [InlineData("exception")]
    public async Task Known_risk_a_premature_commit_followed_by_a_path_that_does_not_commit_is_not_detected(string path)
    {
        await using var x = Start();
        var name = $"premature-commit-then-{path.Replace(' ', '-')}";

        var error = await Record.ExceptionAsync(() => x.Executor.ExecuteAsync(async ct =>
        {
            await WriteAsync(x.Probe, name, ct);
            await RawAsync(x.Probe, "COMMIT", ct);
            await RawAsync(x.Probe, "BEGIN", ct);
            switch (path)
            {
                case "swallowed failure":
                    await Record.ExceptionAsync(() => RawAsync(x.Probe, "SELECT 1 / 0", ct));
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
                Assert.Contains("did not commit it", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
                break;
            case "rollback outcome":
                Assert.Null(error);
                break;
            default:
                Assert.IsType<TimeZoneNotFoundException>(error);
                break;
        }

        Assert.DoesNotContain(_logs.Of(EventCapture.TenantOutcome), e => e.Fields["Outcome"] == "OwnershipViolation");
        Assert.Equal(1L, await Parents(name)); // durable, although the caller saw a refusal, a rollback or an exception
    }

    /// <summary>
    /// TA-22, a <b>characterization of an accepted limitation</b>: a savepoint rollback behind the executor is not
    /// detected (the token is set before any savepoint and survives it). The commit succeeds without the rolled-back
    /// part. Production code has no savepoint call or statement (architecture tests).
    /// </summary>
    [Theory]
    [Trait("Category", "KnownRisk-SavepointRollback")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Known_risk_a_savepoint_rollback_behind_the_executor_is_not_detected(bool throughEf)
    {
        await using var x = Start();
        var kept = throughEf ? "kept-before-ef-savepoint" : "kept-before-raw-savepoint";
        var lost = throughEf ? "lost-after-ef-savepoint" : "lost-after-raw-savepoint";

        Assert.Equal(1, await CommitAsync(x, async ct =>
        {
            await WriteAsync(x.Probe, kept, ct);
            if (throughEf)
            {
                await x.Probe.Database.CurrentTransaction!.CreateSavepointAsync("behind", ct);
                await WriteAsync(x.Probe, lost, ct);
                await x.Probe.Database.CurrentTransaction!.RollbackToSavepointAsync("behind", ct);
            }
            else
            {
                await RawAsync(x.Probe, "SAVEPOINT behind", ct);
                await WriteAsync(x.Probe, lost, ct);
                await RawAsync(x.Probe, "ROLLBACK TO SAVEPOINT behind", ct);
            }
        }));

        Assert.Equal(1L, await Parents(kept));
        Assert.Equal(0L, await Parents(lost));
        Assert.Empty(_logs.Of(EventCapture.TenantOutcome));
    }
}
