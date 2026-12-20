using System.Net;
using System.Text.Json;
using DocRelay.Billing.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.IntegrationTests.Workspaces;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// B01-T01 read operations (design §5.8): getSubscription (SB-1) and listEligiblePrices (PR-1, PR-2) through the real pipeline,
/// their <c>billing.read</c> authorization (AZ-1, AZ-2), tenant isolation (TI-1, TI-3) and the runtime role's catalogue and delete
/// privileges (GR-1), on real PostgreSQL 17.8. Synthetic data only.
/// </summary>
public sealed class BillingApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private BillingTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _kit = await BillingTestKit.CreateAsync(fixture, nameof(BillingApiTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static string SubscriptionPath(Guid workspaceId) => $"/workspaces/{workspaceId:D}/billing/subscription";

    private static string UsagePath(Guid workspaceId) => $"/workspaces/{workspaceId:D}/billing/usage";

    private static string PricesPath(Guid workspaceId, string? query = null) => $"/workspaces/{workspaceId:D}/billing/prices{query}";

    private static Task<HttpResponseMessage> GetAsync(SessionBrowser browser, string path, string? language = null) =>
        browser.SendAsync(HttpMethod.Get, path, null, headers: language is null ? null : new Dictionary<string, string> { ["Accept-Language"] = language });

    private async Task<(SignedInUser Owner, Guid WorkspaceId)> ProvisionedAsync(string country = "TR")
    {
        var created = await _kit.WorkspaceAsync(country);
        Assert.True((await _kit.DeliverAsync(created.WorkspaceId)).IsSuccess);
        return created;
    }

    /// <summary>
    /// A test catalogue state (OD-B01-1 keeps every plan inactive): the seeded Business and Professional plans are activated, and
    /// Business gets a published revision 2 with TR prices 300, 100, 200, 200 (a tie) and one global price of 50. Rows that must
    /// <b>never</b> be listed (code review M-1, security review M-1): the seeded, unpublished revision-1 prices of both active
    /// plans; a published revision 2 of the still inactive Starter plan, with a valid TR price; a revision 3 published one hour
    /// in the future, with a valid TR price; a revision-2 TR price valid only from one hour
    /// ahead; and a revision-2 TR price that expired an hour ago. Returns the created versions and the expected TR order by
    /// (amount, id) in PostgreSQL's uuid order. <see cref="RestoreCatalogueAsync"/> undoes it.
    /// </summary>
    private async Task<(Guid[] Versions, List<Guid> TrOrder)> ActiveTestCatalogueAsync()
    {
        var published = Guid.CreateVersion7();
        var future = Guid.CreateVersion7();
        var inactive = Guid.CreateVersion7();
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.plans SET active = true WHERE id = ANY ($1)",
            (object)new[] { BillingCatalogueSeed.BusinessPlan, BillingCatalogueSeed.ProfessionalPlan });
        foreach (var (version, plan, revision, publishedAt) in new[]
                 {
                     (published, BillingCatalogueSeed.BusinessPlan, 2, "clock_timestamp() - interval '1 day'"),
                     (future, BillingCatalogueSeed.BusinessPlan, 3, "clock_timestamp() + interval '1 hour'"),
                     (inactive, BillingCatalogueSeed.StarterPlan, 2, "clock_timestamp() - interval '1 day'"), // published, but Starter stays inactive
                 })
        {
            await Admin.ExecAsync(_kit.Db, $"""
                INSERT INTO billing.plan_versions (id, plan_id, revision, active_collection_limit, seat_limit, storage_limit_bytes, features, published_at, created_at)
                VALUES ($1, $2, $3, 10, 2, 1000, $4::jsonb, {publishedAt}, clock_timestamp())
                """, version, plan, revision, BillingCatalogueSeed.Features);
        }

        var tr = new List<(long Amount, Guid Id)>();
        foreach (var amount in new long[] { 300, 100, 200, 200 })
        {
            var id = Guid.CreateVersion7();
            tr.Add((amount, id));
            await PriceAsync(id, published, "tr", "TRY", amount, "clock_timestamp() - interval '1 day'", "NULL");
        }

        await PriceAsync(Guid.CreateVersion7(), published, "global", "USD", 50, "clock_timestamp() - interval '1 day'", "NULL");
        await PriceAsync(Guid.CreateVersion7(), future, "tr", "TRY", 10, "clock_timestamp() - interval '1 day'", "NULL"); // unpublished revision
        await PriceAsync(Guid.CreateVersion7(), inactive, "tr", "TRY", 40, "clock_timestamp() - interval '1 day'", "NULL"); // inactive plan
        await PriceAsync(Guid.CreateVersion7(), published, "tr", "TRY", 20, "clock_timestamp() + interval '1 hour'", "NULL"); // not yet valid
        await PriceAsync(Guid.CreateVersion7(), published, "tr", "TRY", 30, "clock_timestamp() - interval '2 days'", "clock_timestamp() - interval '1 hour'"); // expired
        return ([published, future, inactive], [.. tr.OrderBy(static t => t.Amount).ThenBy(static t => t.Id.ToString("D"), StringComparer.Ordinal).Select(static t => t.Id)]);
    }

    private Task PriceAsync(Guid id, Guid version, string region, string currency, long amount, string validFrom, string validTo) =>
        Admin.ExecAsync(_kit.Db, $"""
            INSERT INTO billing.prices (id, plan_version_id, region, currency, interval_code, amount_minor, valid_from, valid_to, created_at)
            VALUES ($1, $2, $3, $4, 'monthly', $5, {validFrom}, {validTo}, clock_timestamp())
            """, id, version, region, currency, amount);

    private async Task RestoreCatalogueAsync(Guid[] versions)
    {
        await Admin.ExecAsync(_kit.Db, "DELETE FROM billing.prices WHERE plan_version_id = ANY ($1)", (object)versions);
        await Admin.ExecAsync(_kit.Db, "DELETE FROM billing.plan_versions WHERE id = ANY ($1)", (object)versions);
        await Admin.ExecAsync(_kit.Db, "UPDATE billing.plans SET active = false");
    }

    /// <summary>
    /// SB-1: unprovisioned 404; a provisioned trial 200 <c>trialing</c> with the SubscriptionView fields, <c>no-store</c> and a strong
    /// ETag; once the trial end passes (fixture moves it into the past, no version change) the status reads <c>expired</c> and the
    /// ETag differs (it hashes the effective status).
    /// </summary>
    [Fact]
    public async Task SB_1_getSubscription_is_404_unprovisioned_trialing_then_expired_with_a_changing_ETag()
    {
        var (owner, workspace) = await _kit.WorkspaceAsync();
        using (var missing = await GetAsync(owner.Browser, SubscriptionPath(workspace)))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("NOT_FOUND", await WorkspaceTestKit.CodeAsync(missing));
        }

        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        string tag;
        using (var trialing = await GetAsync(owner.Browser, SubscriptionPath(workspace)))
        {
            Assert.Equal(HttpStatusCode.OK, trialing.StatusCode);
            Assert.Contains("no-store", trialing.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
            tag = trialing.Headers.ETag?.ToString() ?? "";
            Assert.StartsWith("\"v1.", tag, StringComparison.Ordinal);
            var body = await WorkspaceTestKit.JsonAsync(trialing);
            Assert.Equal(["id", "status", "priceId", "periodEnd", "cancelAtPeriodEnd", "graceUntil", "version"], body.EnumerateObject().Select(static p => p.Name));
            Assert.Equal("trialing", body.GetProperty("status").GetString());
            Assert.Equal(BillingCatalogueSeed.ProfessionalTr, body.GetProperty("priceId").GetGuid());
            Assert.False(body.GetProperty("cancelAtPeriodEnd").GetBoolean());
            Assert.Equal(JsonValueKind.Null, body.GetProperty("graceUntil").ValueKind);
            Assert.Equal("1", body.GetProperty("version").GetString());
            Assert.Equal(await Admin.ScalarAsync<DateTime>(_kit.Db, "SELECT period_end FROM billing.subscriptions WHERE workspace_id = $1", workspace),
                body.GetProperty("periodEnd").GetDateTimeOffset().UtcDateTime);
        }

        await Admin.ExecAsync(_kit.Db, """
            UPDATE billing.subscriptions SET period_start = clock_timestamp() - interval '15 days', period_end = clock_timestamp() - interval '1 day',
                   trial_end = clock_timestamp() - interval '1 day' WHERE workspace_id = $1
            """, workspace);
        using var expired = await GetAsync(owner.Browser, SubscriptionPath(workspace));
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        Assert.Equal("expired", (await WorkspaceTestKit.JsonAsync(expired)).GetProperty("status").GetString());
        Assert.NotEqual(tag, expired.Headers.ETag?.ToString());
        Assert.Equal("1", (await WorkspaceTestKit.JsonAsync(expired)).GetProperty("version").GetString()); // same stored version
    }

    /// <summary>
    /// PR-2 (OD-B01-1 b, I-B3): with only the inactive seeded catalogue the page is empty for TR and global workspaces and in both
    /// languages; an unprovisioned workspace also gets an empty page.
    /// </summary>
    [Fact]
    public async Task PR_2_the_inactive_seed_lists_nothing_in_any_region_or_language()
    {
        var (owner, tr) = await ProvisionedAsync("TR");
        var (globalOwner, global) = await ProvisionedAsync("US");
        var (unprovisionedOwner, unprovisioned) = await _kit.WorkspaceAsync();
        foreach (var (browser, workspace) in new[] { (owner.Browser, tr), (globalOwner.Browser, global), (unprovisionedOwner.Browser, unprovisioned) })
        {
            foreach (var language in new[] { "tr", "en" })
            {
                using var page = await GetAsync(browser, PricesPath(workspace), language);
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.Contains("no-store", page.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
                var body = await WorkspaceTestKit.JsonAsync(page);
                Assert.Equal(0, body.GetProperty("items").GetArrayLength());
                Assert.Equal(JsonValueKind.Null, body.GetProperty("nextCursor").ValueKind);
            }
        }
    }

    /// <summary>
    /// PR-1 and PR-2: with active test plans (prices in both regions, one amount tie), a TR workspace lists only its region's
    /// currently valid prices of published revisions of active plans, in stable (amount, id) order across pages of 2 with the
    /// scoped cursor; a global workspace lists only its own; the unpublished seed revisions, a future-published revision, a not
    /// yet valid and an expired price never appear; a foreign or tampered cursor is 400 INVALID_CURSOR.
    /// </summary>
    [Fact]
    public async Task PR_1_PR_2_active_prices_of_the_subscription_region_page_in_stable_order_with_the_scoped_cursor()
    {
        var (owner, tr) = await ProvisionedAsync("TR");
        var (globalOwner, global) = await ProvisionedAsync("DE");
        var (versions, expected) = await ActiveTestCatalogueAsync();
        try
        {
            await AssertPagesAsync(owner, tr, globalOwner, global, expected);

            // Activating the trial plan changes nothing for provisioning: a new workspace still gets the seeded, unpublished
            // Professional TR price, and that price is never listed.
            var (_, late) = await ProvisionedAsync("TR");
            Assert.Equal(BillingCatalogueSeed.ProfessionalTr, await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT price_id FROM billing.subscriptions WHERE workspace_id = $1", late));
        }
        finally
        {
            await RestoreCatalogueAsync(versions);
        }
    }

    private static async Task AssertPagesAsync(SignedInUser owner, Guid tr, SignedInUser globalOwner, Guid global, List<Guid> expected)
    {
        var seen = new List<Guid>();
        string? cursor = null;
        string? firstCursor = null;
        do
        {
            using var page = await GetAsync(owner.Browser, PricesPath(tr, "?limit=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))), "en");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var body = await WorkspaceTestKit.JsonAsync(page);
            foreach (var item in body.GetProperty("items").EnumerateArray())
            {
                Assert.Equal(["id", "planVersionId", "planName", "region", "currency", "interval", "amountMinor", "activeCollections", "seats", "storageBytes"],
                    item.EnumerateObject().Select(static p => p.Name));
                Assert.Equal(("tr", "TRY"), (item.GetProperty("region").GetString(), item.GetProperty("currency").GetString()));
                seen.Add(item.GetProperty("id").GetGuid());
            }

            cursor = body.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : body.GetProperty("nextCursor").GetString();
            firstCursor ??= cursor;
        }
        while (cursor is not null);

        Assert.Equal(expected, seen);

        using (var globalPage = await GetAsync(globalOwner.Browser, PricesPath(global)))
        {
            var items = (await WorkspaceTestKit.JsonAsync(globalPage)).GetProperty("items");
            Assert.Equal([(50L, "global", "USD")], items.EnumerateArray()
                .Select(static i => (i.GetProperty("amountMinor").GetInt64(), i.GetProperty("region").GetString(), i.GetProperty("currency").GetString())));
        }

        // The cursor is bound to the workspace, the caller and the list: replaying it elsewhere is INVALID_CURSOR.
        using (var foreign = await GetAsync(globalOwner.Browser, PricesPath(global, "?cursor=" + Uri.EscapeDataString(firstCursor!))))
        {
            Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
            Assert.Equal("INVALID_CURSOR", await WorkspaceTestKit.CodeAsync(foreign));
        }

        using var tampered = await GetAsync(owner.Browser, PricesPath(tr, "?cursor=" + Uri.EscapeDataString(firstCursor! + "x")));
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        Assert.Equal("INVALID_CURSOR", await WorkspaceTestKit.CodeAsync(tampered));
    }

    /// <summary>
    /// AZ-1 and TI-1 (I-B8, permission matrix <c>billing.read</c>: Owner, Admin): Owner and Admin 200; Member and Viewer 403;
    /// a removed member, a non-member and a member of another workspace 404; anonymous 401, on both operations.
    /// </summary>
    [Fact]
    public async Task AZ_1_TI_1_billing_reads_are_Owner_and_Admin_only_and_never_reveal_another_workspace()
    {
        var (owner, workspace) = await ProvisionedAsync();
        var (otherOwner, _) = await ProvisionedAsync();
        var admin = await _kit.MemberAsync(workspace, "admin");
        var member = await _kit.MemberAsync(workspace, "member");
        var viewer = await _kit.MemberAsync(workspace, "viewer");
        var removed = await _kit.MemberAsync(workspace, "admin", "removed");
        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Host);
        var anonymous = await SessionBrowser.OpenAsync(_kit.Host);

        foreach (var path in new[] { SubscriptionPath(workspace), PricesPath(workspace), UsagePath(workspace) })
        {
            foreach (var (browser, expected, code) in new (SessionBrowser, HttpStatusCode, string?)[]
                     {
                         (owner.Browser, HttpStatusCode.OK, null),
                         (admin.Browser, HttpStatusCode.OK, null),
                         (member.Browser, HttpStatusCode.Forbidden, "FORBIDDEN"),
                         (viewer.Browser, HttpStatusCode.Forbidden, "FORBIDDEN"),
                         (removed.Browser, HttpStatusCode.NotFound, "NOT_FOUND"),
                         (outsider.Browser, HttpStatusCode.NotFound, "NOT_FOUND"),
                         (otherOwner.Browser, HttpStatusCode.NotFound, "NOT_FOUND"),
                         (anonymous, HttpStatusCode.Unauthorized, "AUTH_REQUIRED"),
                     })
            {
                using var response = await GetAsync(browser, path);
                Assert.True(expected == response.StatusCode, $"{path}: expected {(int)expected}, got {(int)response.StatusCode}");
                if (code is not null)
                {
                    Assert.Equal(code, await WorkspaceTestKit.CodeAsync(response));
                }
            }
        }
    }

    /// <summary>
    /// GU-1 (FR-064, design §5.8): getUsage is <c>items: []</c> for an unprovisioned workspace; for a trial it lists seats, active
    /// collections and storage (that order) with the entitlement limit and the authoritative committed and reserved counters,
    /// including an open reservation; <c>asOf</c> is the database time; <c>no-store</c>; exactly the UsageView fields.
    /// </summary>
    [Fact]
    public async Task GU_1_getUsage_reports_the_limits_and_counters_of_the_workspace()
    {
        var (owner, workspace) = await _kit.WorkspaceAsync();
        using (var empty = await GetAsync(owner.Browser, UsagePath(workspace)))
        {
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            var body = await WorkspaceTestKit.JsonAsync(empty);
            Assert.Equal(["items", "asOf"], body.EnumerateObject().Select(static p => p.Name));
            Assert.Equal(0, body.GetProperty("items").GetArrayLength());
        }

        Assert.True((await _kit.DeliverAsync(workspace)).IsSuccess);
        await _kit.InUnitOfWorkAsync(workspace, (port, _, ct) => port.ReserveAsync(
            new DocRelay.Billing.Contracts.UsageReservationRequest(DocRelay.Billing.Contracts.QuotaDimension.StorageBytes,
                DocRelay.Billing.Contracts.UsageAdmission.NewStart, Guid.CreateVersion7(), "gu-1", 1234), ct));
        var before = await Admin.ScalarAsync<DateTime>(_kit.Db, "SELECT clock_timestamp()");
        using var usage = await GetAsync(owner.Browser, UsagePath(workspace), "tr");
        Assert.Equal(HttpStatusCode.OK, usage.StatusCode);
        Assert.Contains("no-store", usage.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
        var view = await WorkspaceTestKit.JsonAsync(usage);
        Assert.Equal(["seats|3|1|0", "active_collections|75|0|0", "storage_bytes|25000000000|0|1234"], view.GetProperty("items").EnumerateArray()
            .Select(static i =>
            {
                Assert.Equal(["dimension", "limit", "committed", "reserved"], i.EnumerateObject().Select(static p => p.Name));
                return $"{i.GetProperty("dimension").GetString()}|{i.GetProperty("limit").GetInt64()}|{i.GetProperty("committed").GetInt64()}|{i.GetProperty("reserved").GetInt64()}";
            }));
        Assert.True(view.GetProperty("asOf").GetDateTimeOffset().UtcDateTime >= before);
    }

    /// <summary>AZ-2 (I-B8): the Owner of a suspended workspace gets 404 on every billing read.</summary>
    [Fact]
    public async Task AZ_2_a_suspended_workspace_is_404_even_for_its_owner()
    {
        var (owner, workspace) = await ProvisionedAsync();
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.workspaces SET status = 'suspended' WHERE id = $1", workspace);
        foreach (var path in new[] { SubscriptionPath(workspace), PricesPath(workspace), UsagePath(workspace) })
        {
            using var response = await GetAsync(owner.Browser, path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    /// <summary>
    /// TI-3 and GR-1 (I-B8, I-B9) as the real runtime login: without a scope, or in another workspace's scope, no billing tenant
    /// row is visible; the catalogue is readable without a scope but cannot be written; no billing row can be deleted or a
    /// subscription updated; a tenant row cannot be inserted for another workspace.
    /// </summary>
    [Fact]
    public async Task TI_3_GR_1_the_runtime_role_sees_only_its_scope_and_cannot_write_the_catalogue_or_delete()
    {
        var (_, workspace) = await ProvisionedAsync();
        var runtime = _kit.Db.RuntimeConnectionString;
        foreach (var table in new[] { "subscriptions", "entitlements", "usage_accounts", "usage_ledger" })
        {
            Assert.Equal(0, await RoleSql.ScalarAsync(runtime, $"SELECT count(*) FROM billing.{table}"));
            Assert.Equal(0, await RoleSql.ScalarAsync(runtime, $"SELECT count(*) FROM billing.{table}", workspace: Guid.CreateVersion7()));
            Assert.True(await RoleSql.ScalarAsync(runtime, $"SELECT count(*) FROM billing.{table}", workspace: workspace) >= 1);
        }

        Assert.True(await RoleSql.ScalarAsync(runtime, "SELECT count(*) FROM billing.prices") >= 6); // readable without a scope
        await RoleSql.AssertDeniedAsync(runtime, "INSERT INTO billing.plans (id, code, name, active, created_at) VALUES (gen_random_uuid(), 'starter', 'x', true, now())");
        await RoleSql.AssertDeniedAsync(runtime, "UPDATE billing.prices SET amount_minor = 0");
        await RoleSql.AssertDeniedAsync(runtime, "UPDATE billing.plans SET active = true");
        await RoleSql.AssertDeniedAsync(runtime, "DELETE FROM billing.plan_versions");
        foreach (var table in new[] { "subscriptions", "entitlements", "usage_accounts", "usage_reservations", "usage_ledger" })
        {
            await RoleSql.AssertDeniedAsync(runtime, $"DELETE FROM billing.{table}", workspace: workspace);
        }

        await RoleSql.AssertDeniedAsync(runtime, "UPDATE billing.subscriptions SET status = 'active'", workspace: workspace);
        await RoleSql.AssertDeniedAsync(runtime, "UPDATE billing.entitlements SET features = '{}'::jsonb", workspace: workspace);
        await RoleSql.AssertDeniedAsync(runtime, "UPDATE billing.subscriptions SET ended_at = now()", workspace: workspace);
        await RoleSql.AssertDeniedAsync(runtime, "INSERT INTO billing.subscriptions (id, workspace_id, price_id, status, provider, period_start, period_end, trial_end, cancel_at_period_end, version, created_at, provider_subscription_id) VALUES (gen_random_uuid(), $1, $2, 'active', 'paddle', now(), now() + interval '1 day', NULL, false, 1, now(), 'x')",
            workspace: workspace, values: [workspace, BillingCatalogueSeed.ProfessionalTr]);

        // RLS WITH CHECK: an insert for another workspace than the scope is refused (42501 is the RLS violation code).
        var other = Guid.CreateVersion7();
        await RoleSql.AssertDeniedAsync(runtime,
            "INSERT INTO billing.usage_accounts (id, workspace_id, dimension, committed, reserved, version, created_at) VALUES (gen_random_uuid(), $1, 'seats', 0, 0, 1, now())",
            workspace: workspace, values: [other]);
    }
}
