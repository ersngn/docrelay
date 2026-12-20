using System.Data.Common;
using System.Text.Json;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// Synthetic billing rows written as the database administrator (B01 tests only; the runtime role cannot write them for a
/// workspace it is not provisioning). Identifiers and stable codes only; no PII.
/// </summary>
internal static class BillingFixtures
{
    /// <summary>
    /// An internal trial for <paramref name="workspaceId"/> on the seeded Professional TR price, whose entitlement snapshot lists
    /// exactly <paramref name="operations"/>. The trial ends <paramref name="trialEndsIn"/> after the database time (one day by
    /// default; a negative value is an expired trial).
    /// </summary>
    public static async Task<Guid> GrantTrialAsync(IDatabaseEndpoints db, Guid workspaceId, IReadOnlyList<string> operations, TimeSpan? trialEndsIn = null,
        string status = "trialing")
    {
        var subscription = Guid.CreateVersion7();
        var ends = (trialEndsIn ?? TimeSpan.FromDays(1)).TotalSeconds;
        await Admin.ExecAsync(db, """
            INSERT INTO billing.subscriptions (id, workspace_id, price_id, status, provider, period_start, period_end, trial_end, version, created_at)
            VALUES ($1, $2, $3, $4, 'docrelay', clock_timestamp() - interval '30 days', clock_timestamp() + interval '30 days',
                    clock_timestamp() + make_interval(secs => $5), 1, clock_timestamp())
            """, subscription, workspaceId, BillingCatalogueSeed.ProfessionalTr, status, ends);
        await Admin.ExecAsync(db, """
            INSERT INTO billing.entitlements (id, workspace_id, subscription_id, plan_version_id, active_collection_limit, seat_limit,
                                              storage_limit_bytes, features, version, created_at)
            VALUES ($1, $2, $3, $4, 75, 3, 25000000000, $5::jsonb, 1, clock_timestamp())
            """, Guid.CreateVersion7(), workspaceId, subscription, BillingCatalogueSeed.ProfessionalV1, Features(operations));
        return subscription;
    }

    /// <summary>Replaces the operation list of the workspace's entitlement snapshot.</summary>
    public static Task SetOperationsAsync(IDatabaseEndpoints db, Guid workspaceId, IReadOnlyList<string> operations) =>
        Admin.ExecAsync(db, "UPDATE billing.entitlements SET features = $2::jsonb, version = version + 1 WHERE workspace_id = $1",
            workspaceId, Features(operations));

    public static string Features(IReadOnlyList<string> operations) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["operations"] = operations, ["storageOverageBasisPoints"] = 1000 });

    /// <summary>The account counters of one dimension as "committed/reserved".</summary>
    public static Task<string> CountersAsync(IDatabaseEndpoints db, Guid workspaceId, string dimension) => Admin.ScalarAsync<string>(db,
        "SELECT committed || '/' || reserved FROM billing.usage_accounts WHERE workspace_id = $1 AND dimension = $2", workspaceId, dimension);

    /// <summary>QR-7 (I-B6): for every account, the ledger sums equal the counters; every reservation key has its ledger rows.</summary>
    public static async Task AssertLedgerMatchesCountersAsync(IDatabaseEndpoints db, Guid workspaceId)
    {
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, """
            SELECT count(*) FROM billing.usage_accounts a
            CROSS JOIN LATERAL (SELECT coalesce(sum(l.committed_delta), 0) AS c, coalesce(sum(l.reserved_delta), 0) AS r FROM billing.usage_ledger l
                                WHERE l.workspace_id = a.workspace_id AND l.usage_account_id = a.id) t
            WHERE a.workspace_id = $1 AND (a.committed <> t.c OR a.reserved <> t.r)
            """, workspaceId));
        Assert.Equal(0L, await Admin.ScalarAsync<long>(db, """
            SELECT count(*) FROM billing.usage_reservations r
            WHERE r.workspace_id = $1 AND NOT EXISTS (SELECT 1 FROM billing.usage_ledger l WHERE l.workspace_id = r.workspace_id
                AND l.reservation_id = r.id AND l.operation_key = 'r:' || r.idempotency_key)
            """, workspaceId));
    }

    /// <summary>Rows of every billing tenant table for one workspace: subscriptions, entitlements, accounts, reservations, ledger.</summary>
    public static async Task<(long Subscriptions, long Entitlements, long Accounts, long Reservations, long Ledger)> RowsAsync(IDatabaseEndpoints db, Guid workspaceId) =>
        (await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM billing.subscriptions WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM billing.entitlements WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM billing.usage_accounts WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM billing.usage_reservations WHERE workspace_id = $1", workspaceId),
         await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM billing.usage_ledger WHERE workspace_id = $1", workspaceId));
}

/// <summary>
/// Fails a command whose text contains <paramref name="marker"/> before it is sent (so the connection and transaction stay
/// usable): a fault in one statement of the code under test, never in the executor.
/// </summary>
internal sealed class FailingStatementInterceptor(string marker) : DbCommandInterceptor
{
    public int Failures { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CommandText.Contains(marker, StringComparison.Ordinal))
        {
            Failures++;
            throw new InvalidOperationException("Injected statement failure (test).");
        }

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}
