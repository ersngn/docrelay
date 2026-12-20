using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.Billing.Infrastructure.Quotas;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using Microsoft.EntityFrameworkCore;

namespace DocRelay.UnitTests.Billing;

/// <summary>
/// B01-T02 unit level: QR-8 (the port's preconditions throw before any data access) and the allowance parser behind QR-2
/// ("a missing or invalid value means no allowance"; the database CHECK keeps such rows out, so this rule is pinned here).
/// </summary>
public sealed class QuotaTests
{
    private sealed class UnitOfWork(bool active) : ITenantUnitOfWork
    {
        public bool IsAvailable => true;

        public bool IsActive => active;

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The port never opens a unit of work.");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static UsageReservations Port(bool active, bool entered)
    {
        var scope = new WorkspaceScope();
        if (entered)
        {
            scope.Enter(Guid.CreateVersion7());
        }

        var db = new BillingDbContext(new DbContextOptionsBuilder<BillingDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=unreachable;Username=docrelay_app").Options, scope);
        return new UsageReservations(db, new UnitOfWork(active), scope);
    }

    private static UsageReservationRequest Request(string key = "k") =>
        new(QuotaDimension.StorageBytes, UsageAdmission.NewStart, Guid.CreateVersion7(), key, 1);

    [Fact]
    public async Task QR_8_outside_a_unit_of_work_or_without_a_scope_every_member_throws_before_any_data_access()
    {
        foreach (var (active, entered) in new[] { (false, true), (true, false), (false, false) })
        {
            var port = Port(active, entered);
            foreach (var call in new Func<Task>[] { () => port.ReserveAsync(Request(), Ct), () => port.CommitAsync("k", Ct), () => port.ReleaseAsync("k", Ct) })
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(call);
                Assert.Contains("tenant unit of work", error.Message, StringComparison.Ordinal); // the precondition, not a connection failure
            }
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Port(true, true).ReserveAsync(Request(), cancelled.Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Port(true, true).ReserveAsync(null!, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Port(true, true).CommitAsync(null!, Ct));
    }

    [Theory]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":1000}""", 1000)]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":0}""", 0)]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":10000}""", 10000)]
    [InlineData("""{"operations":[]}""", 0)]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":"1000"}""", 0)]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":10.5}""", 0)]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":-1}""", 0)]
    [InlineData("""{"operations":[],"storageOverageBasisPoints":10001}""", 0)]
    [InlineData("""[1000]""", 0)]
    [InlineData("""not json""", 0)]
    [InlineData("", 0)]
    public void QR_2_a_missing_or_invalid_allowance_is_no_allowance(string features, int expected) =>
        Assert.Equal(expected, PlanFeatures.StorageOverageBasisPoints(features));
}
