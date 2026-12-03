using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// P1-E §7, a <b>characterization of a known latent risk</b> (not a desired behaviour), reproducible on real PostgreSQL.
/// The tenant mechanisms commit whenever the work reports success. If work catches a failed raw statement (PostgreSQL
/// has then aborted the transaction) and no further statement runs, COMMIT silently rolls everything back while the
/// caller is told it committed. Findings:
/// <list type="bullet">
/// <item>Idempotent pipeline commands are protected incidentally: the receipt write after the handler fails with 25P02,
/// so the command fails and nothing is reported as committed.</item>
/// <item>The tenant unit of work itself (the path of every non-idempotent command through <c>TransactionBehavior</c>)
/// and the standalone <c>ExecuteInTenantTransactionAsync</c> report success for nothing committed.</item>
/// </list>
/// The control plane refuses such a commit since PR #23; the tenant side does not yet. No production code does this
/// today (the only provider catch in a tenant path, the idempotency lock-timeout, returns a failure result). The
/// correction belongs to P1-D and needs owner authorization; when it lands, the known-risk tests below must be inverted.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
[Trait("Category", "KnownRisk-P1D")]
public sealed class TenantAbortedTransactionCharacterizationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private readonly Guid _wa = Guid.CreateVersion7();
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(TenantAbortedTransactionCharacterizationTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private Task<long> Parents(string name) => _h.AdminScalarAsync("SELECT count(*) FROM tenancy_probe.parents WHERE name = $1", name);

    [Fact]
    public async Task Idempotent_commands_are_protected_by_the_receipt_write()
    {
        _h.Faults.SwallowDatabaseError = true;
        await using var scope = _h.Api.CreateAsyncScope();
        await Assert.ThrowsAnyAsync<Exception>(() => scope.ServiceProvider.GetRequiredService<IDispatcher>()
            .SendAsync(new CreateParent(_wa, "swallowed", MessagingHarness.Key("k-p1e-7-000000001", "swallowed")), Ct));
        _h.Faults.SwallowDatabaseError = false;

        Assert.Equal(0L, await Parents("swallowed"));
        Assert.Equal(0L, await _h.AdminScalarAsync("SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1", _wa));
    }

    [Fact]
    public async Task Known_risk_the_unit_of_work_commits_an_aborted_transaction_without_error()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var uow = scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>();
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        await uow.BeginAsync(Ct);
        await probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "uow-lost" });
            await probe.SaveChangesAsync(ct);
            try
            {
                await probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", ct);
            }
            catch (Exception)
            {
                // the wrong handler code being characterized
            }
        }, Ct);
        await uow.CommitAsync(Ct); // no exception: reported as committed …

        Assert.Equal(0L, await Parents("uow-lost")); // … but PostgreSQL rolled the aborted transaction back
    }

    [Fact]
    public async Task Known_risk_the_standalone_transaction_commits_an_aborted_transaction_without_error()
    {
        await using var scope = _h.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_wa);
        var probe = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        var returned = await probe.ExecuteInTenantTransactionAsync(async ct =>
        {
            probe.Parents.Add(new ProbeParent { Id = Guid.CreateVersion7(), WorkspaceId = _wa, Name = "standalone-lost" });
            await probe.SaveChangesAsync(ct);
            try
            {
                await probe.Database.ExecuteSqlAsync($"SELECT 1 / 0", ct);
            }
            catch (Exception)
            {
            }

            return "committed";
        }, Ct);

        Assert.Equal("committed", returned);
        Assert.Equal(0L, await Parents("standalone-lost"));
    }
}
