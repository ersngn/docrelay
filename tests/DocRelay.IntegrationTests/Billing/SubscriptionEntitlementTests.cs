using DocRelay.Billing.Contracts;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// B01-T01 production entitlement provider on real data (design §5.5; EQ-1, EQ-7, EQ-8, EQ-9; invariant I-B2, I-B10): a trial
/// provisioned by the real consumer grants exactly the eight seeded operations; every other state is None; the share lock
/// serializes against an entitlement writer and the database time is read after the wait. Synthetic data only.
/// </summary>
public sealed class SubscriptionEntitlementTests(PostgresFixture fixture) : IAsyncLifetime
{
    private BillingTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await BillingTestKit.CreateAsync(fixture, nameof(SubscriptionEntitlementTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private async Task<EntitlementDecision> CheckAsync(Guid workspaceId, EntitlementDimension dimension)
    {
        using var scope = _kit.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspaceId);
        var provider = scope.ServiceProvider.GetRequiredService<IEntitlementQuery>();
        return await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>()
            .ExecuteAsync(async ct => TransactionOutcome.Rollback(await provider.CheckAsync(dimension, ct)), Ct);
    }

    private async Task<Dictionary<string, EntitlementDecision>> AllAsync(Guid workspaceId)
    {
        var result = new Dictionary<string, EntitlementDecision>(StringComparer.Ordinal);
        foreach (var dimension in EntitlementDimension.All)
        {
            result[dimension.OperationName] = await CheckAsync(workspaceId, dimension);
        }

        return result;
    }

    /// <summary>EQ-1 and EQ-8 (OD-B01-4): a provisioned trial grants the eight non-checkout operations; CreateCheckout is None.</summary>
    [Fact]
    public async Task EQ_1_EQ_8_a_provisioned_trial_grants_the_eight_operations_and_never_checkout()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        Assert.All((await AllAsync(workspace)).Values, static d => Assert.Equal(EntitlementDecision.None, d)); // unprovisioned
        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);

        var decisions = await AllAsync(workspace);
        Assert.Equal(EntitlementDecision.None, decisions[EntitlementDimension.CreateCheckout.OperationName]);
        Assert.All(decisions.Where(static d => d.Key != EntitlementDimension.CreateCheckout.OperationName),
            static d => Assert.Equal(EntitlementDecision.Granted, d.Value));
    }

    /// <summary>
    /// EQ-7 (OD-B01-6, I-B2): an expired trial, an ended subscription, a non-trialing status and a features list with non-string
    /// entries are None for every dimension.
    /// </summary>
    [Fact]
    public async Task EQ_7_expired_ended_unknown_status_and_malformed_features_are_None_everywhere()
    {
        var all = EntitlementDimension.All.Select(static d => d.OperationName).ToList();
        var (_, expired) = await _kit.WorkspaceAsync();
        await BillingFixtures.GrantTrialAsync(_kit.Db, expired, all, trialEndsIn: TimeSpan.FromSeconds(-1));
        var (_, ended) = await _kit.WorkspaceAsync();
        await BillingFixtures.GrantTrialAsync(_kit.Db, ended, all);
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.subscriptions SET ended_at = clock_timestamp() WHERE workspace_id = $1", ended);
        var (_, active) = await _kit.WorkspaceAsync();
        await BillingFixtures.GrantTrialAsync(_kit.Db, active, all, status: "active");
        var (_, malformed) = await _kit.WorkspaceAsync();
        await BillingFixtures.GrantTrialAsync(_kit.Db, malformed, all);
        await Admin.ExecAsync(_kit.Db, """
            UPDATE billing.entitlements SET features = '{"operations":[1,null,{"name":"InviteMember"},["InviteMember"]],"storageOverageBasisPoints":0}'::jsonb
            WHERE workspace_id = $1
            """, malformed);

        foreach (var workspace in new[] { expired, ended, active, malformed })
        {
            Assert.All((await AllAsync(workspace)).Values, static d => Assert.Equal(EntitlementDecision.None, d));
        }
    }

    /// <summary>
    /// EQ-9 (design §5.5, I-B10, standards §14): an entitlement writer holds <c>FOR NO KEY UPDATE</c> on the entitlement row; the
    /// provider blocks on its share lock (pg_locks). The trial ends while it waits (the writer holds the lock until the database
    /// time passes the trial end); after release the provider answers None, so its clock was read after the wait.
    /// </summary>
    [Fact]
    public async Task EQ_9_the_provider_waits_for_an_entitlement_writer_and_reads_the_time_after_the_wait()
    {
        var (_, workspace) = await _kit.WorkspaceAsync();
        await BillingFixtures.GrantTrialAsync(_kit.Db, workspace, [EntitlementDimension.InviteMember.OperationName], trialEndsIn: TimeSpan.FromSeconds(2));

        await using var writer = new NpgsqlConnection(_kit.Db.AdminConnectionString);
        await writer.OpenAsync(Ct);
        await using var transaction = await writer.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT id FROM billing.entitlements WHERE workspace_id = $1 FOR NO KEY UPDATE", writer, transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = workspace });
            await lockRow.ExecuteScalarAsync(Ct);
        }

        var check = CheckAsync(workspace, EntitlementDimension.InviteMember);
        await _kit.WaitForLockWaitAsync();
        Assert.False(check.IsCompleted);
        while (!await Admin.ScalarAsync<bool>(_kit.Db, "SELECT clock_timestamp() > trial_end FROM billing.subscriptions WHERE workspace_id = $1", workspace))
        {
            await Task.Delay(100, Ct);
        }

        await transaction.CommitAsync(Ct);
        Assert.Equal(EntitlementDecision.None, await check);
    }
}
