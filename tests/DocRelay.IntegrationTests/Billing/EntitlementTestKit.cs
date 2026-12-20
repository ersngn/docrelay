using System.Net;
using System.Text.Json;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// ENT-00 kit: the W01 kit (real business sessions, real control-plane and tenant persistence on an isolated PostgreSQL 17.8
/// database with the runtime roles, durable idempotency) with
/// <list type="bullet">
/// <item><see cref="Default"/>: the production composition, so the probe resolves the production Billing registration
/// (<see cref="SubscriptionEntitlementQuery"/>; the kit's workspaces are unprovisioned, because no Worker runs, so every gated
/// operation is refused: "an unprovisioned workspace on the production provider", B01 OD-B01-7);</item>
/// <item>a controlled host (started on demand) whose port is the test-only <see cref="ControlledEntitlementQuery"/>
/// (positive control and fault injection).</item>
/// </list>
/// Each host has its own owner and workspace created through the API. Synthetic data only.
/// </summary>
internal sealed class EntitlementTestKit : IAsyncDisposable
{
    private EntitlementTestKit(WorkspaceTestKit workspaces, TestApiHost host, SignedInUser owner, Guid workspaceId)
    {
        Workspaces = workspaces;
        Default = host;
        Owner = owner;
        WorkspaceId = workspaceId;
    }

    public WorkspaceTestKit Workspaces { get; }

    public TestApiHost Default { get; }

    public SignedInUser Owner { get; }

    public Guid WorkspaceId { get; }

    public IsolatedDatabase Db => Workspaces.Db;

    public static async Task<EntitlementTestKit> CreateAsync(PostgresFixture fixture, string owner)
    {
        var workspaces = await WorkspaceTestKit.CreateAsync(fixture, owner);
        var host = await workspaces.StartAsync(durableIdempotency: true);
        var (user, workspaceId) = await OwnerWithWorkspaceAsync(workspaces, host);
        return new EntitlementTestKit(workspaces, host, user, workspaceId);
    }

    public static async Task<(SignedInUser Owner, Guid WorkspaceId)> OwnerWithWorkspaceAsync(WorkspaceTestKit workspaces, TestApiHost host)
    {
        var user = await workspaces.SignedInUserAsync(host);
        using var created = await WorkspaceTestKit.CreateAsync(user.Browser, WorkspaceTestKit.NewKey());
        return (user, await WorkspaceTestKit.CreatedIdAsync(created));
    }

    /// <summary>A host on the same database and key ring whose entitlement port is the controlled test provider.</summary>
    public async Task<(TestApiHost Host, EntitlementControl Control, SignedInUser Owner, Guid WorkspaceId)> ControlledAsync(
        ControlMode mode = ControlMode.Granted)
    {
        var control = new EntitlementControl { Mode = mode };
        var host = await Workspaces.StartAsync(afterComposition: services =>
        {
            services.RemoveAll<IEntitlementQuery>();
            services.AddSingleton(control);
            services.AddScoped<IEntitlementQuery, ControlledEntitlementQuery>();
        }, generateKeys: false, durableIdempotency: true);
        var (owner, workspaceId) = await OwnerWithWorkspaceAsync(Workspaces, host);
        return (host, control, owner, workspaceId);
    }

    /// <summary>A host whose composition has no entitlement port at all (T-08).</summary>
    public Task<TestApiHost> WithoutPortAsync() =>
        Workspaces.StartAsync(afterComposition: static services => services.RemoveAll<IEntitlementQuery>(), generateKeys: false,
            durableIdempotency: true);

    /// <summary>A second signed-in user with a membership in <paramref name="workspaceId"/>.</summary>
    public async Task<SignedInUser> MemberAsync(TestApiHost host, Guid workspaceId, string role, string status = "active")
    {
        var user = await Workspaces.SignedInUserAsync(host);
        await WorkspaceFixtures.AddMemberAsync(Db, workspaceId, user.UserId, role, status);
        return user;
    }

    public static string NewKey() => $"ent00-{Guid.NewGuid():N}";

    public static Task<HttpResponseMessage> ProbeAsync(
        SessionBrowser browser, Guid workspaceId, string operationName, string? key = null, string? note = null, string? variant = null,
        string? language = null)
    {
        var headers = new Dictionary<string, string> { ["Idempotency-Key"] = key ?? NewKey() };
        if (language is not null)
        {
            headers["Accept-Language"] = language;
        }

        return browser.SendAsync(HttpMethod.Post, $"/probe/workspaces/{workspaceId:D}/gated/{operationName}",
            new Dictionary<string, object?> { ["note"] = note ?? "synthetic", ["variant"] = variant }, headers: headers);
    }

    /// <summary>
    /// The one effect counter of every probe test (T-03/P-01/P-02/T-04 share it): the probe's outbox events and its
    /// idempotency rows for one workspace, and the number of rows in every table of schema <c>billing</c> (its EF migration
    /// history excluded; security review m4: rows, so a denial that writes a billing row is caught once B01 adds tables).
    /// Compared as a before/after delta, because the W01 bootstrap already wrote other outbox rows for the workspace.
    /// </summary>
    public async Task<(long Events, long Keys, long BillingRows)> EffectsAsync(Guid workspaceId) =>
        (await Admin.ScalarAsync<long>(Db,
                "SELECT count(*) FROM messaging.outbox_messages WHERE workspace_id = $1 AND payload->>'action' = $2",
                workspaceId, GatedProbeHandler.Action),
            await Admin.ScalarAsync<long>(Db,
                "SELECT count(*) FROM messaging.idempotency_requests WHERE workspace_id = $1 AND operation = $2",
                workspaceId, EntitlementProbeEndpoints.Operation),
            await Admin.ScalarAsync<long>(Db, """
                SELECT coalesce(sum((xpath('/row/c/text()',
                    query_to_xml(format('SELECT count(*) AS c FROM %I.%I', schemaname, tablename), false, true, '')))[1]::text::bigint), 0)::bigint
                FROM pg_tables WHERE schemaname = 'billing' AND tablename <> '__ef_migrations_history'
                """));

    /// <summary>
    /// B01: the rows of every billing <b>tenant</b> table (those with a <c>workspace_id</c> column), all workspaces; the seeded
    /// global catalogue is excluded.
    /// </summary>
    public Task<long> TenantBillingRowsAsync() => Admin.ScalarAsync<long>(Db, """
        SELECT coalesce(sum((xpath('/row/c/text()',
            query_to_xml(format('SELECT count(*) AS c FROM %I.%I', t.schemaname, t.tablename), false, true, '')))[1]::text::bigint), 0)::bigint
        FROM pg_tables t
        WHERE t.schemaname = 'billing' AND t.tablename <> '__ef_migrations_history'
          AND EXISTS (SELECT 1 FROM information_schema.columns c
                      WHERE c.table_schema = t.schemaname AND c.table_name = t.tablename AND c.column_name = 'workspace_id')
        """);

    /// <summary>T-13: the probe runs on the real path (durable store, real tenant unit of work, the intended provider).</summary>
    public static void AssertRealPath(TestApiHost host, Type? provider)
    {
        using var scope = host.Services.CreateScope();
        Assert.Equal("PostgresIdempotencyStore", scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().GetType().Name);
        Assert.Equal("TenantUnitOfWork", scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().GetType().Name);
        var providers = scope.ServiceProvider.GetServices<IEntitlementQuery>().Select(static p => p.GetType()).ToList();
        Assert.Equal(provider is null ? [] : [provider], providers); // null: the composition has no port (T-08)
    }

    public static Task<JsonElement> JsonAsync(HttpResponseMessage response) => WorkspaceTestKit.JsonAsync(response);

    public static Task<string?> CodeAsync(HttpResponseMessage response) => WorkspaceTestKit.CodeAsync(response);

    public static async Task AssertPlanRestrictedAsync(HttpResponseMessage response, string because)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{because}: {(int)response.StatusCode}");
        Assert.Equal("PLAN_RESTRICTED", await CodeAsync(response));
    }

    public ValueTask DisposeAsync() => Workspaces.DisposeAsync();
}
