using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// P1-D targeted review §7, a <b>characterization of a latent risk</b> in the merged control-plane executor (not a
/// desired behaviour; reproducible on real PostgreSQL with the real <c>docrelay_control</c> role). The control plane
/// refuses a commit after any failed command its command guard saw, but EF command interception does not see a reader
/// that fails while its rows are consumed (measured during the P1-D audit). If work swallows such a failure and asks for a
/// commit, PostgreSQL has aborted the transaction and silently rolls the COMMIT back while the caller is told it
/// committed. No production control-plane code swallows a database exception from a query today (the only catch,
/// <c>IdentityUserStore</c>'s unique-violation catch on SaveChanges, is a failed command the guard sees), so this is a
/// latent infrastructure defect, not a reachable production one. Correction proposal: the tenant executor's verified
/// commit (a probe pipelined before COMMIT, one round trip), with separate owner approval; that change must invert this
/// test.
/// </summary>
[Trait("Category", "KnownRisk-ControlPlaneMidStream")]
public sealed class ControlPlaneMidStreamCharacterizationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private IdentityHarness _h = null!;
    private Guid _account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(ControlPlaneMidStreamCharacterizationTests));
        _h = IdentityHarness.Create(db);
        Assert.True((await _h.RegisterAsync("owner@example.test")).IsSuccess);
        _account = await Admin.ScalarAsync<Guid>(db, "SELECT id FROM identity.users");
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<string> StampAsync() => Admin.ScalarAsync<string>(db, "SELECT concurrency_stamp FROM identity.users");

    [Fact]
    public async Task Known_risk_a_swallowed_mid_stream_reader_failure_is_reported_as_committed_but_nothing_commits()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var before = await StampAsync();

        var reported = await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "lost"), ct)); // the write really happened
            try
            {
                // Fails at row 1500 while the rows are read: no command-failed event, yet PostgreSQL aborts the transaction.
                await context.Database.SqlQuery<int>($"SELECT 1 / (1500 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            }
            catch (Exception)
            {
                // The wrong work being characterized.
            }

            return TransactionOutcome.Commit("committed");
        }, Ct);

        Assert.Equal("committed", reported); // reported as committed …
        Assert.Equal(before, await StampAsync()); // … but PostgreSQL rolled the aborted transaction back
    }

    /// <summary>Positive control: the same work without the failing reader commits, so the lost write above is lost because
    /// of the abort, not because the update did nothing.</summary>
    [Fact]
    public async Task Control_the_same_work_without_the_failing_reader_commits()
    {
        await using var scope = _h.Services.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<IControlPlaneTransaction>();
        var context = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();

        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, async ct =>
        {
            Assert.Equal(1, await context.Set<DocRelayUser>().Where(u => u.Id == _account)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, "kept"), ct));
            await context.Database.SqlQuery<int>($"SELECT 1 / (3001 - g) AS \"Value\" FROM generate_series(1, 3000) g").ToListAsync(ct);
            return TransactionOutcome.Commit(0);
        }, Ct);

        Assert.Equal("kept", await StampAsync());
    }
}
