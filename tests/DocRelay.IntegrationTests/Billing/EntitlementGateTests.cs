using System.Net;
using DocRelay.Billing.Contracts;
using DocRelay.Billing.Infrastructure.Entitlements;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Billing.EntitlementTestKit;

namespace DocRelay.IntegrationTests.Billing;

/// <summary>
/// ENT-00 "§10.37 PLAN_RESTRICTED" (ADR-015 §7, A9.5 D-11; the ENT-00 evidence record §8–§9): the test-only gated probe on the
/// real pipeline, real PostgreSQL 17.8 with the runtime roles and RLS, and durable idempotency. The W01 part of §10.37 stays
/// W01's (<c>S10_37_W01_part_…</c>); this is the ENT-00 part. Synthetic data only.
/// </summary>
public sealed class EntitlementGateTests(PostgresFixture fixture) : IAsyncLifetime
{
    private EntitlementTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await EntitlementTestKit.CreateAsync(fixture, nameof(EntitlementGateTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    private static readonly (long, long, long) Nothing = (0, 0, 0);

    private static (long, long, long) Delta((long E, long K, long B) after, (long E, long K, long B) before) =>
        (after.E - before.E, after.K - before.K, after.B - before.B);

    // ---------- P-01: the production default refuses every gated dimension, with no effect ----------

    [Fact]
    public async Task P_01_S10_37_PLAN_RESTRICTED_every_gated_dimension_is_refused_by_the_production_default_and_writes_nothing()
    {
        AssertRealPath(_kit.Default, typeof(SubscriptionEntitlementQuery));
        var before = await _kit.EffectsAsync(_kit.WorkspaceId);
        foreach (var dimension in EntitlementDimension.All)
        {
            using var en = await ProbeAsync(_kit.Owner.Browser, _kit.WorkspaceId, dimension.OperationName, language: "en");
            await AssertPlanRestrictedAsync(en, dimension.OperationName);
            Assert.Equal("Plan does not permit this operation.", (await JsonAsync(en)).GetProperty("title").GetString());
        }

        using var tr = await ProbeAsync(_kit.Owner.Browser, _kit.WorkspaceId, EntitlementDimension.CreateCollectionDraft.OperationName, language: "tr");
        await AssertPlanRestrictedAsync(tr, "tr");
        Assert.Equal("Paket bu işlemi desteklemiyor.", (await JsonAsync(tr)).GetProperty("title").GetString());

        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(_kit.WorkspaceId), before)); // no outbox event, no reservation, no billing table
        // B01: the billing schema now holds the seeded global catalogue; the workspace (unprovisioned: no Worker runs) has no
        // billing tenant row at all, before or after the denials.
        Assert.Equal(0, await _kit.TenantBillingRowsAsync());
    }

    // ---------- P-02: positive control ----------

    [Fact]
    public async Task P_02_positive_control_a_granted_operation_writes_its_effect_and_receipt_once_and_a_replay_adds_nothing()
    {
        var (host, _, owner, workspace) = await _kit.ControlledAsync(ControlMode.Granted);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var before = await _kit.EffectsAsync(workspace);
        var key = NewKey();

        using var created = await ProbeAsync(owner.Browser, workspace, "InviteMember", key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
        Assert.Equal((1L, 1L, 0L), Delta(await _kit.EffectsAsync(workspace), before));

        using var replayed = await ProbeAsync(owner.Browser, workspace, "InviteMember", key);
        Assert.Equal(HttpStatusCode.Created, replayed.StatusCode);
        Assert.Equal(id, (await JsonAsync(replayed)).GetProperty("id").GetGuid());
        Assert.Equal((1L, 1L, 0L), Delta(await _kit.EffectsAsync(workspace), before));
    }

    // ---------- T-03 / T-03b: an effect written before the check is rolled back by the denial ----------

    [Fact]
    public async Task T_03_an_effect_written_before_the_check_is_rolled_back_by_the_denial_and_kept_when_granted()
    {
        AssertRealPath(_kit.Default, typeof(SubscriptionEntitlementQuery));
        var before = await _kit.EffectsAsync(_kit.WorkspaceId);
        using var denied = await ProbeAsync(_kit.Owner.Browser, _kit.WorkspaceId, "SendCollection", variant: "effectFirst");
        await AssertPlanRestrictedAsync(denied, "effectFirst on the default");
        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(_kit.WorkspaceId), before));

        // T-03b: the same variant, granted: the counter sees exactly the variant's one write.
        var (host, _, owner, workspace) = await _kit.ControlledAsync(ControlMode.Granted);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var grantedBefore = await _kit.EffectsAsync(workspace);
        using var granted = await ProbeAsync(owner.Browser, workspace, "SendCollection", variant: "effectFirst");
        Assert.Equal(HttpStatusCode.Created, granted.StatusCode);
        Assert.Equal((1L, 1L, 0L), Delta(await _kit.EffectsAsync(workspace), grantedBefore));
    }

    // ---------- P-03: a denial leaves no reservation, so the same key runs the full checks again ----------

    [Fact]
    public async Task P_03_after_a_denial_the_same_key_is_a_new_request_and_succeeds_once_the_workspace_is_entitled()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.None);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var before = await _kit.EffectsAsync(workspace);
        var key = NewKey();
        using (var first = await ProbeAsync(owner.Browser, workspace, "CreateBatch", key, note: "first"))
        {
            await AssertPlanRestrictedAsync(first, "first");
        }

        using (var otherPayload = await ProbeAsync(owner.Browser, workspace, "CreateBatch", key, note: "a different payload"))
        {
            await AssertPlanRestrictedAsync(otherPayload, "same key, different payload: not IDEMPOTENCY_CONFLICT");
        }

        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(workspace), before));
        control.Mode = ControlMode.Granted;
        using var granted = await ProbeAsync(owner.Browser, workspace, "CreateBatch", key, note: "first");
        Assert.Equal(HttpStatusCode.Created, granted.StatusCode);
        Assert.Equal((1L, 1L, 0L), Delta(await _kit.EffectsAsync(workspace), before));
        Assert.Equal(3, control.Seen.Count(static s => s.Dimension == "CreateBatch")); // the full checks ran on every attempt
    }

    // ---------- T-04: concurrent same-key requests while denied ----------

    [Fact]
    public async Task T_04_concurrent_same_key_requests_while_denied_are_both_refused_and_leave_nothing()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.Hold);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var before = await _kit.EffectsAsync(workspace);
        var key = NewKey();

        var first = ProbeAsync(owner.Browser, workspace, "RetryBatchItems", key);
        await control.HoldEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken); // reserved, now checking
        var second = ProbeAsync(owner.Browser, workspace, "RetryBatchItems", key);
        await _kit.Workspaces.WaitForLockWaitersAsync("transactionid", 1, "docrelay_app"); // waits on the first's reservation
        control.HoldRelease.Release();

        using var one = await first;
        using var two = await second;
        await AssertPlanRestrictedAsync(one, "first");
        await AssertPlanRestrictedAsync(two, "second, after the first rolled back");
        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(workspace), before));
    }

    // ---------- P-04, T-05: authorization precedes the entitlement check ----------

    [Fact]
    public async Task P_04_anonymous_outsider_removed_member_and_viewer_are_refused_before_any_entitlement_check()
    {
        AssertRealPath(_kit.Default, typeof(SubscriptionEntitlementQuery));
        var before = await _kit.EffectsAsync(_kit.WorkspaceId);
        var anonymous = await SessionBrowser.OpenAsync(_kit.Default); // a valid CSRF token, no session
        var outsider = await _kit.Workspaces.SignedInUserAsync(_kit.Default);
        var removed = await _kit.MemberAsync(_kit.Default, _kit.WorkspaceId, "member", "removed");
        var viewer = await _kit.MemberAsync(_kit.Default, _kit.WorkspaceId, "viewer");

        foreach (var (who, browser, status, code) in new[]
                 {
                     ("anonymous", anonymous, HttpStatusCode.Unauthorized, "AUTH_REQUIRED"),
                     ("outsider", outsider.Browser, HttpStatusCode.NotFound, "NOT_FOUND"),
                     ("removed", removed.Browser, HttpStatusCode.NotFound, "NOT_FOUND"),
                     ("viewer", viewer.Browser, HttpStatusCode.Forbidden, "FORBIDDEN"),
                 })
        {
            using var response = await ProbeAsync(browser, _kit.WorkspaceId, "InviteMember");
            Assert.True(response.StatusCode == status, $"{who}: {(int)response.StatusCode}");
            Assert.Equal(code, await CodeAsync(response));
        }

        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(_kit.WorkspaceId), before));
    }

    [Fact]
    public async Task T_05_an_owner_or_admin_only_operation_answers_403_to_a_member_and_409_to_an_admin()
    {
        AssertRealPath(_kit.Default, typeof(SubscriptionEntitlementQuery));
        var member = await _kit.MemberAsync(_kit.Default, _kit.WorkspaceId, "member");
        var admin = await _kit.MemberAsync(_kit.Default, _kit.WorkspaceId, "admin");
        using (var asMember = await ProbeAsync(member.Browser, _kit.WorkspaceId, "InviteMember", variant: "adminOnly"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, asMember.StatusCode);
        }

        using var asAdmin = await ProbeAsync(admin.Browser, _kit.WorkspaceId, "InviteMember", variant: "adminOnly");
        await AssertPlanRestrictedAsync(asAdmin, "admin reaches the entitlement check");
    }

    // ---------- T-06: the denial discloses nothing ----------

    [Fact]
    public async Task T_06_the_denial_body_carries_only_the_problem_fields_and_nothing_is_logged_as_an_error()
    {
        AssertRealPath(_kit.Default, typeof(SubscriptionEntitlementQuery));
        var errorsBefore = _kit.Workspaces.Session.Logs.Events.Count(static e => e.Level >= LogLevel.Error);
        using var response = await ProbeAsync(_kit.Owner.Browser, _kit.WorkspaceId, "CreateCheckout");
        await AssertPlanRestrictedAsync(response, "default");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var names = (await JsonAsync(response)).EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["code", "status", "title", "traceId", "type"], names);
        foreach (var dimension in EntitlementDimension.All)
        {
            Assert.DoesNotContain(dimension.OperationName, body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("Entitlement", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(errorsBefore, _kit.Workspaces.Session.Logs.Events.Count(static e => e.Level >= LogLevel.Error));
    }

    // ---------- P-05 / T-09: a provider failure is a 500 that leaves nothing, not even a reservation ----------

    [Fact]
    public async Task P_05_T_09_a_provider_failure_is_500_without_detail_and_a_same_key_retry_runs_again()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.Throw);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var errorsBefore = _kit.Workspaces.Session.Logs.Events.Count(static e => e.Level >= LogLevel.Error);
        var before = await _kit.EffectsAsync(workspace);
        var key = NewKey();
        using (var failed = await ProbeAsync(owner.Browser, workspace, "InitializeUpload", key))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal("INTERNAL_ERROR", await CodeAsync(failed));
            Assert.DoesNotContain(EntitlementControl.SecretDetail, await failed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
                StringComparison.Ordinal);
        }

        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(workspace), before));
        // Positive control for T-06's log assertion: the capture is live, so an error is seen here.
        Assert.True(_kit.Workspaces.Session.Logs.Events.Count(static e => e.Level >= LogLevel.Error) > errorsBefore);
        control.Mode = ControlMode.None;
        using var retried = await ProbeAsync(owner.Browser, workspace, "InitializeUpload", key);
        await AssertPlanRestrictedAsync(retried, "the retry reserves again (never OPERATION_IN_PROGRESS)");
    }

    // ---------- P-06, T-01, P-09: inside the command's transaction, for the entered workspace only ----------

    [Fact]
    public async Task P_06_the_provider_is_called_inside_an_active_unit_of_work_for_the_route_workspace()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.None);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        using var response = await ProbeAsync(owner.Browser, workspace, "AcceptInvitation");
        await AssertPlanRestrictedAsync(response, "none");
        var seen = Assert.Single(control.Seen);
        Assert.Equal((true, (Guid?)workspace, "AcceptInvitation"), seen);
    }

    [Fact]
    public async Task T_01_a_provider_reading_through_the_billing_context_shares_the_commands_transaction_and_scope()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.TransactionProbe);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        using var response = await ProbeAsync(owner.Browser, workspace, "ReopenCollection");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        // The probe's reservation is uncommitted while the provider runs: only the same transaction can see it.
        Assert.Equal(1L, control.OwnReservationsSeen);
        Assert.Equal(workspace.ToString("D"), control.WorkspaceSetting);
    }

    [Fact]
    public async Task P_09_a_member_of_one_workspace_cannot_make_the_provider_evaluate_another()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.Granted);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var (_, other) = await EntitlementTestKit.OwnerWithWorkspaceAsync(_kit.Workspaces, host);
        using (var crossed = await ProbeAsync(owner.Browser, other, "CreateBatch"))
        {
            Assert.Equal(HttpStatusCode.NotFound, crossed.StatusCode);
        }

        using var own = await ProbeAsync(owner.Browser, workspace, "CreateBatch");
        Assert.Equal(HttpStatusCode.Created, own.StatusCode);
        Assert.All(control.Seen, s => Assert.Equal(workspace, s.Workspace));
        Assert.NotEmpty(control.Seen);
    }

    // ---------- P-07, P-08: replay semantics (OD-2) ----------

    [Fact]
    public async Task P_07_a_replay_after_the_entitlement_is_withdrawn_returns_the_original_resource_and_a_new_key_is_refused()
    {
        var (host, control, owner, workspace) = await _kit.ControlledAsync(ControlMode.Granted);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var key = NewKey();
        using var created = await ProbeAsync(owner.Browser, workspace, "SendCollection", key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
        var after = await _kit.EffectsAsync(workspace);
        var checks = control.Seen.Count;

        control.Mode = ControlMode.None;
        using (var replayed = await ProbeAsync(owner.Browser, workspace, "SendCollection", key))
        {
            Assert.Equal(HttpStatusCode.Created, replayed.StatusCode);
            Assert.Equal(id, (await JsonAsync(replayed)).GetProperty("id").GetGuid());
        }

        Assert.Equal(checks, control.Seen.Count); // the replay evaluated no entitlement
        Assert.Equal(after, await _kit.EffectsAsync(workspace)); // and wrote nothing
        using var fresh = await ProbeAsync(owner.Browser, workspace, "SendCollection");
        await AssertPlanRestrictedAsync(fresh, "a new key");
    }

    [Fact]
    public async Task P_08_a_replay_by_a_removed_member_is_404_without_the_receipt()
    {
        var (host, _, _, workspace) = await _kit.ControlledAsync(ControlMode.Granted);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var member = await _kit.MemberAsync(host, workspace, "member");
        var key = NewKey();
        using (var created = await ProbeAsync(member.Browser, workspace, "CreateCollectionDraft", key))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET status = 'removed' WHERE user_id = $1 AND workspace_id = $2",
            member.UserId, workspace);
        using var replayed = await ProbeAsync(member.Browser, workspace, "CreateCollectionDraft", key);
        Assert.Equal(HttpStatusCode.NotFound, replayed.StatusCode);
        Assert.False((await JsonAsync(replayed)).TryGetProperty("id", out _));
    }

    // ---------- P-10: only Granted permits ----------

    [Fact]
    public async Task P_10_an_undefined_decision_value_is_a_denial()
    {
        var (host, _, owner, workspace) = await _kit.ControlledAsync(ControlMode.Undefined);
        AssertRealPath(host, typeof(ControlledEntitlementQuery));
        var before = await _kit.EffectsAsync(workspace);
        using var response = await ProbeAsync(owner.Browser, workspace, "InviteMember");
        await AssertPlanRestrictedAsync(response, "(EntitlementDecision)2");
        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(workspace), before));
    }

    // ---------- T-08: no port registered fails closed ----------

    [Fact]
    public async Task T_08_without_a_registered_port_the_gated_handler_cannot_run_and_nothing_is_granted()
    {
        var host = await _kit.WithoutPortAsync();
        AssertRealPath(host, null);
        var (owner, workspace) = await EntitlementTestKit.OwnerWithWorkspaceAsync(_kit.Workspaces, host);
        var outsider = await _kit.Workspaces.SignedInUserAsync(host);
        var anonymous = await SessionBrowser.OpenAsync(host);
        var before = await _kit.EffectsAsync(workspace);

        foreach (var (who, browser, status) in new[]
                 {
                     ("member", owner.Browser, HttpStatusCode.InternalServerError),
                     ("outsider", outsider.Browser, HttpStatusCode.InternalServerError), // resolution precedes authorization
                     ("anonymous", anonymous, HttpStatusCode.Unauthorized), // the middleware answers first
                 })
        {
            using var response = await ProbeAsync(browser, workspace, "CreateCheckout");
            Assert.True(response.StatusCode == status, $"{who}: {(int)response.StatusCode}");
        }

        Assert.Equal(Nothing, Delta(await _kit.EffectsAsync(workspace), before));
    }
}
