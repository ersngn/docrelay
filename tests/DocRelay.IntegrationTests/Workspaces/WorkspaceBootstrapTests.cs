using System.Net;
using System.Text.RegularExpressions;
using DocRelay.IntegrationTests.Api;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DocRelay.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// The W01 bootstrap flow end to end (ADR-015 §5 with Amendment A9; §10.29–§10.37): the HTTP API with real business sessions,
/// the real control-plane and tenant persistence on PostgreSQL 17.8 (<c>docrelay_control</c> and <c>docrelay_app</c>), and
/// faults injected in the database itself (test-only triggers) or at a port, never by mocking a successful commit.
/// </summary>
public sealed partial class WorkspaceBootstrapTests(PostgresFixture fixture) : IAsyncLifetime
{
    private WorkspaceTestKit _kit = null!;

    public async ValueTask InitializeAsync() => _kit = await WorkspaceTestKit.CreateAsync(fixture, nameof(WorkspaceBootstrapTests));

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    // ---------- §10.29 and acceptance criterion 1 (atomic owner, membership, settings, events) ----------

    [Fact]
    public async Task S10_29_creation_is_atomic_and_a_same_key_replay_returns_the_same_201_while_a_different_payload_is_409()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();

        using var created = await CreateAsync(owner.Browser, key, Body(name: "  Çağrı Ünlü Hukuk  "));
        var id = await CreatedIdAsync(created);
        var body = await JsonAsync(created);
        Assert.Equal(["id", "name", "status", "role", "locale", "timeZone", "billingCountry", "currency", "version"], body.EnumerateObject().Select(static p => p.Name));
        Assert.Equal("Çağrı Ünlü Hukuk", body.GetProperty("name").GetString()); // NFC, trimmed
        Assert.Equal("active", body.GetProperty("status").GetString());
        Assert.Equal("owner", body.GetProperty("role").GetString());
        Assert.Equal("TRY", body.GetProperty("currency").GetString());
        Assert.Equal("1", body.GetProperty("version").GetString());
        Assert.Equal("no-store", created.Headers.CacheControl?.ToString());
        var etag = Assert.Single(created.Headers.GetValues("ETag"));
        // ADR-023 (OD-W02-6): the shared EntityTag form over the registry version and the caller's membership id and version.
        Assert.Matches("^\"v1\\.[A-Za-z0-9_-]{24}\"$", etag);
        Assert.Equal(7, ((id.ToByteArray(bigEndian: true)[6] >> 4) & 0x0f));

        // The rows of one logical creation, written together: registry, owner membership, settings, two events.
        Assert.Equal((1L, 1L, 1L, 2L, 2L), await _kit.RowsOfAsync(id));
        Assert.Equal("owner|active|" + owner.UserId, await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT role || '|' || status || '|' || user_id FROM workspace.memberships WHERE workspace_id = $1", id));
        Assert.Equal("link_only|false|||tr", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT default_access_policy || '|' || owner_mfa_required || '|' || coalesce(retention_days::text, '') || '|'
                   || coalesce(link_ttl_hours::text, '') || '|' || locale
            FROM workspace.settings WHERE workspace_id = $1
            """, id));
        Assert.Equal("TR|TRY|unassigned|Europe/Istanbul|tr|", await Admin.ScalarAsync<string>(_kit.Db, """
            SELECT billing_country || '|' || currency || '|' || region_code || '|' || time_zone || '|' || locale || '|' || coalesce(country_verified_at::text, '')
            FROM workspace.workspaces WHERE id = $1
            """, id));
        Assert.Matches("^cagri-unlu-hukuk-[0-9a-hjkmnp-tv-z]{26}$", await Admin.ScalarAsync<string>(_kit.Db, "SELECT slug FROM workspace.workspaces WHERE id = $1", id));
        Assert.Equal(["audit.audit_requested", "workspaces.workspace_created"], await Admin.ColumnAsync<string>(_kit.Db,
            "SELECT event_type FROM messaging.outbox_messages WHERE workspace_id = $1 ORDER BY event_type", id));
        Assert.Equal("completed|201", await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT status || '|' || status_code FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));

        using var replay = await CreateAsync(owner.Browser, key, Body(name: "Çağrı Ünlü Hukuk"));
        Assert.Equal(id, await CreatedIdAsync(replay));
        Assert.Equal(etag, Assert.Single(replay.Headers.GetValues("ETag")));

        using var conflict = await CreateAsync(owner.Browser, key, Body(name: "Another name"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(conflict));
        Assert.False(conflict.Headers.Contains("Retry-After")); // permanent: waiting does not help (D-23)

        await _kit.AssertOneLogicalCreationAsync(id, owner.UserId); // TX-17 after the replay and the conflict
        Assert.Equal(1L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
    }

    // ---------- §10.30 ----------

    [Fact]
    public async Task S10_30_sixteen_parallel_same_key_requests_create_exactly_one_workspace()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        await AssertOneWorkspaceFromParallelRequestsAsync(owner, [.. Enumerable.Repeat(owner.Browser, 16)]);
    }

    [Fact]
    public async Task S10_30_sixteen_parallel_same_key_requests_split_over_two_api_instances_create_exactly_one_workspace()
    {
        var first = await _kit.StartAsync();
        var second = await _kit.StartAsync(generateKeys: false); // a replica on the same key ring
        var owner = await _kit.SignedInUserAsync(first);
        var other = owner.Browser.On(second);
        await AssertOneWorkspaceFromParallelRequestsAsync(owner, [.. Enumerable.Range(0, 16).Select(i => i % 2 == 0 ? owner.Browser : other)]);
    }

    private async Task AssertOneWorkspaceFromParallelRequestsAsync(SignedInUser owner, SessionBrowser[] browsers)
    {
        var key = NewKey();
        var responses = await Task.WhenAll(browsers.Select(b => CreateAsync(b, key)));
        try
        {
            var created = responses.Where(static r => r.StatusCode == HttpStatusCode.Created).ToList();
            Assert.NotEmpty(created);
            var ids = new HashSet<Guid>();
            foreach (var response in created)
            {
                ids.Add(await CreatedIdAsync(response));
            }

            var id = Assert.Single(ids);
            foreach (var response in responses.Where(static r => r.StatusCode != HttpStatusCode.Created))
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(response));
                Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            }

            Assert.Equal((1L, 1L, 1L, 2L, 2L), await _kit.RowsOfAsync(id));
            Assert.Equal(1L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
            Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));

            // Every later same-key request replays the one workspace.
            using var replay = await CreateAsync(owner.Browser, key);
            Assert.Equal(id, await CreatedIdAsync(replay));
            await _kit.AssertOneLogicalCreationAsync(id, owner.UserId); // TX-17 after 16 concurrent attempts and a replay
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    // ---------- §10.31: crash between phase B and phase C ----------

    [Fact]
    public async Task S10_31_a_lost_phase_C_still_answers_201_and_the_next_same_key_request_replays_and_repairs_the_reservation()
    {
        var lostCompletion = new CompletionFault();
        var host = await _kit.StartAsync(afterComposition: lostCompletion.Install);
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();

        using var created = await CreateAsync(owner.Browser, key);
        var id = await CreatedIdAsync(created); // phase B committed and was verified: 201 although phase C failed
        Assert.Equal(1, lostCompletion.Attempts);
        Assert.Equal("pending|true", await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT status || '|' || (lease_token IS NOT NULL) FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));

        using var replay = await CreateAsync(owner.Browser, key);
        Assert.Equal(id, await CreatedIdAsync(replay));
        Assert.Equal("completed|201|false", await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT status || '|' || status_code || '|' || (lease_token IS NOT NULL) FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
        await _kit.AssertOneLogicalCreationAsync(id, owner.UserId); // TX-17 after the repair
    }

    // ---------- §10.32 and the phase B fault matrix ----------

    [Theory]
    [InlineData("workspace.memberships", "")] // after the registry insert
    [InlineData("workspace.settings", "")] // after the owner membership
    [InlineData("messaging.outbox_messages", "NEW.event_type = 'workspaces.workspace_created'")] // after the settings
    [InlineData("messaging.outbox_messages", "NEW.event_type = 'audit.audit_requested'")] // after the first outbox append
    public async Task S10_32_a_fault_anywhere_in_phase_B_rolls_everything_back_and_a_takeover_reuses_the_same_reserved_id(string table, string condition)
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        await InstallFailingTriggerAsync(table, condition);

        using (var failed = await CreateAsync(owner.Browser, key))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        var reserved = await Admin.ScalarAsync<Guid>(_kit.Db, "SELECT created_workspace_id FROM workspace.creation_requests WHERE user_id = $1", owner.UserId);
        Assert.Equal((0L, 0L, 0L, 0L, 0L), await _kit.RowsOfAsync(reserved)); // nothing of phase B survived
        Assert.Equal("pending", await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));

        // The lease is still live: a retry is told to wait, and nothing is created.
        using (var busy = await CreateAsync(owner.Browser, key))
        {
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(busy));
            Assert.NotNull(busy.Headers.RetryAfter);
        }

        await DropFailingTriggerAsync(table);
        await _kit.ExpireLeaseAsync(owner.UserId);
        using var taken = await CreateAsync(owner.Browser, key);
        Assert.Equal(reserved, await CreatedIdAsync(taken)); // the same server-generated UUIDv7
        await _kit.AssertOneLogicalCreationAsync(reserved, owner.UserId); // TX-17 after a failed attempt and a takeover
        Assert.Equal(1L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
    }

    [Fact]
    public async Task B4_a_refused_phase_B_commit_is_never_201_and_never_completes_the_reservation()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        await Admin.ExecAsync(_kit.Db, """
            CREATE FUNCTION workspace.test_fail_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure'; END $$;
            CREATE CONSTRAINT TRIGGER test_fail_at_commit AFTER INSERT ON workspace.settings
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION workspace.test_fail_at_commit();
            """);

        using (var failed = await CreateAsync(owner.Browser, NewKey()))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "messaging.outbox_messages"));
        Assert.Equal("pending", await Admin.ScalarAsync<string>(_kit.Db, "SELECT status FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
    }

    // ---------- §10.33 ----------

    [Fact]
    public async Task S10_33_A_cannot_replay_B_operation_or_become_owner_of_B_reserved_id()
    {
        var host = await _kit.StartAsync();
        var a = await _kit.SignedInUserAsync(host);
        var b = await _kit.SignedInUserAsync(host);
        var key = NewKey();

        using var ofB = await CreateAsync(b.Browser, key);
        var wb = await CreatedIdAsync(ofB);

        // The same key and payload from A is A's own, independent operation.
        using var ofA = await CreateAsync(a.Browser, key);
        var wa = await CreatedIdAsync(ofA);
        Assert.NotEqual(wb, wa);

        // B's reserved id can never be reserved for A: UNIQUE (created_workspace_id) rejects it (§10.19).
        var stolen = NewKey();
        await WorkspaceFixtures.SeedReservationAsync(_kit.Db, a.UserId, stolen, Guid.CreateVersion7(), "pending");
        var duplicate = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            Admin.ExecAsync(_kit.Db, "UPDATE workspace.creation_requests SET created_workspace_id = $1 WHERE idempotency_key = $2", wb, stolen));
        Assert.Equal("23505", duplicate.SqlState);

        // A reservation of A that points at another existing workspace of B (one with no reservation, forged in the fixture)
        // never makes A a member: a pending one loses the registry arbiter (409, nothing written), a completed one is not a
        // replay (404).
        var other = await WorkspaceFixtures.SeedWorkspaceAsync(_kit.Db, b.UserId);
        var forged = stolen;
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.creation_requests SET created_workspace_id = $1, lease_until = now() - interval '1 second', request_hash = $2 WHERE idempotency_key = $3",
            other, await FingerprintAsync(a, key), forged);
        using (var takeover = await CreateAsync(a.Browser, forged))
        {
            Assert.Equal(HttpStatusCode.Conflict, takeover.StatusCode);
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(takeover));
        }

        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.creation_requests SET status = 'completed', status_code = 201, completed_at = now() WHERE idempotency_key = $1", forged);
        using (var replay = await CreateAsync(a.Browser, forged))
        {
            Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
        }

        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.memberships WHERE workspace_id = ANY ($1) AND user_id = $2",
            new[] { wb, other }, a.UserId));
        Assert.Equal((1L, 1L, 1L, 2L, 2L), await _kit.RowsOfAsync(wb));
        Assert.Equal(1L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.memberships WHERE workspace_id = $1", other));
    }

    /// <summary>The request hash A's own request with this payload produced (so the forged reservation matches it).</summary>
    private async Task<byte[]> FingerprintAsync(SignedInUser user, string key) =>
        await Admin.ScalarAsync<byte[]>(_kit.Db, "SELECT request_hash FROM workspace.creation_requests WHERE user_id = $1 AND idempotency_key = $2", user.UserId, key);

    // ---------- §10.34, D-9, D-10, D-20 ----------

    [Fact]
    public async Task S10_34_a_non_member_gets_404_and_never_sees_the_workspace_in_the_directory()
    {
        var host = await _kit.StartAsync();
        var a = await _kit.SignedInUserAsync(host);
        var b = await _kit.SignedInUserAsync(host);
        using var created = await CreateAsync(a.Browser, NewKey());
        var wa = await CreatedIdAsync(created);

        using (var detail = await b.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{wa}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
            Assert.Equal("NOT_FOUND", await CodeAsync(detail));
        }

        using (var unknown = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{Guid.CreateVersion7()}", null))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("NOT_FOUND", await CodeAsync(unknown)); // the same answer: existence never leaks
        }

        using (var list = await b.Browser.SendAsync(HttpMethod.Get, "/workspaces", null))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal(0, (await JsonAsync(list)).GetProperty("items").GetArrayLength());
        }

        using (var anonymous = await SessionBrowser.OpenAsync(host).ContinueWith(static t => t.Result.SendAsync(HttpMethod.Get, $"/workspaces/{Guid.Empty}", null)).Unwrap())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        using (var own = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{wa}", null))
        {
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.Equal("owner", (await JsonAsync(own)).GetProperty("role").GetString());
        }
    }

    [Theory]
    [InlineData("removed", "owner", HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData("suspended", "owner", HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData("active", "admin", HttpStatusCode.NotFound, HttpStatusCode.OK)] // a demoted creator: replay needs the owner (D-9)
    public async Task A_completed_reservation_is_never_authority_replay_and_detail_follow_the_current_membership(
        string status, string role, HttpStatusCode replayStatus, HttpStatusCode detailStatus)
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        using var created = await CreateAsync(owner.Browser, key);
        var id = await CreatedIdAsync(created);
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.memberships SET status = $1, role = $2 WHERE workspace_id = $3", status, role, id);

        using var replay = await CreateAsync(owner.Browser, key);
        Assert.Equal(replayStatus, replay.StatusCode);
        using var detail = await owner.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{id}", null);
        Assert.Equal(detailStatus, detail.StatusCode);
        Assert.Equal(1L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("deletion_pending")]
    [InlineData("deleted")]
    public async Task D20_a_workspace_that_is_not_active_is_neither_listed_nor_opened_nor_replayed(string status)
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        var key = NewKey();
        using var created = await CreateAsync(owner.Browser, key);
        var id = await CreatedIdAsync(created);
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.workspaces SET status = $1 WHERE id = $2", status, id);

        using var list = await owner.Browser.SendAsync(HttpMethod.Get, "/workspaces", null);
        Assert.Equal(0, (await JsonAsync(list)).GetProperty("items").GetArrayLength());
        using var detail = await owner.Browser.SendAsync(HttpMethod.Get, $"/workspaces/{id}", null);
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        using var replay = await CreateAsync(owner.Browser, key);
        Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
    }

    // ---------- §10.36 and §10.37 (W01 part) ----------

    [Fact]
    public async Task S10_36_creation_writes_no_subscription_entitlement_usage_or_other_billing_row()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        using var created = await CreateAsync(owner.Browser, NewKey());
        await CreatedIdAsync(created);

        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT coalesce(sum((xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I.%I', n.nspname, c.relname), false, true, '')))[1]::text::bigint), 0)::bigint
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'r' AND n.nspname = 'billing' AND c.relname <> '__ef_migrations_history'
              AND NOT (n.nspname || '.' || c.relname = ANY ($1)) -- B01's seeded, read-only global catalogue is reference data
            """, (object)CatalogInvariants.GlobalTablesWithoutRls.ToArray()));
        // Nothing outside the schemas W01 writes (workspace, messaging) and the account data (identity) holds a row.
        Assert.Equal(0L, await Admin.ScalarAsync<long>(_kit.Db, """
            SELECT coalesce(sum((xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I.%I', n.nspname, c.relname), false, true, '')))[1]::text::bigint), 0)::bigint
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'r' AND n.nspname NOT IN ('identity', 'workspace', 'messaging', 'pg_catalog', 'information_schema')
              AND n.nspname NOT LIKE 'pg\_%' AND c.relname <> '__ef_migrations_history'
              AND NOT (n.nspname || '.' || c.relname = ANY ($1))
            """, (object)CatalogInvariants.GlobalTablesWithoutRls.ToArray()));
    }

    /// <summary>
    /// §10.37, W01 part (ADR-015 A9, owner decision D-11): creating a workspace makes no plan-gated operation reachable. Every
    /// operation whose OpenAPI responses list <c>PLAN_RESTRICTED</c> or <c>QUOTA_EXCEEDED</c> is unrouted (404) for the
    /// new owner. The <c>409 PLAN_RESTRICTED</c> part belongs to ENT-00 and each gated story; it is not claimed here.
    /// </summary>
    [Fact]
    public async Task S10_37_W01_part_no_plan_gated_operation_becomes_reachable_after_creating_a_workspace()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        using var created = await CreateAsync(owner.Browser, NewKey());
        var id = await CreatedIdAsync(created);

        var gated = PlanGatedOperations();
        Assert.Equal(["acceptInvitation", "createBatch", "createCheckout", "createCollectionDraft", "initializeUpload", "inviteMember", "reopenCollection",
            "retryBatchItems", "sendCollection"], gated.Select(static g => g.Name).Order(StringComparer.Ordinal)); // the ADR-015 §7 list
        foreach (var (name, method, path) in gated)
        {
            var concrete = Placeholder().Replace(path, m => m.Value == "{workspaceId}" ? id.ToString() : Guid.CreateVersion7().ToString());
            using var response = await owner.Browser.SendAsync(new HttpMethod(method), concrete, new Dictionary<string, object?>(),
                headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey(), ["If-Match"] = "\"x\"" });
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{name} {method} {path}: {(int)response.StatusCode}");
        }
    }

    /// <summary>Operations whose OpenAPI responses list PLAN_RESTRICTED or QUOTA_EXCEEDED (the ADR-015 §7 derivation).</summary>
    private static List<(string Name, string Method, string Path)> PlanGatedOperations()
    {
        var result = new List<(string, string, string)>();
        string? path = null, method = null, name = null;
        var gated = false;
        void Flush()
        {
            if (gated && path is not null && method is not null && name is not null)
            {
                result.Add((name, method.ToUpperInvariant(), path));
            }

            gated = false;
            name = null;
        }

        foreach (var line in File.ReadLines(Path.Combine(RepositoryRoot(), "docs", "api", "openapi.yaml")))
        {
            if (OpenApiPath().Match(line) is { Success: true } p)
            {
                Flush();
                path = p.Groups[1].Value;
                method = null;
            }
            else if (OpenApiMethod().Match(line) is { Success: true } m)
            {
                Flush();
                method = m.Groups[1].Value;
            }
            else if (OpenApiOperationId().Match(line) is { Success: true } o)
            {
                name = o.Groups[1].Value;
            }
            else if (method is not null && GatedCode().IsMatch(line))
            {
                gated = true;
            }
            else if (line.StartsWith("components:", StringComparison.Ordinal))
            {
                Flush();
                break;
            }
        }

        return result;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DocRelay.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [GeneratedRegex(@"^  (/\S*):$")]
    private static partial Regex OpenApiPath();

    [GeneratedRegex(@"^    (get|post|put|patch|delete):$")]
    private static partial Regex OpenApiMethod();

    [GeneratedRegex(@"^      operationId: (\w+)$")]
    private static partial Regex OpenApiOperationId();

    [GeneratedRegex(@"^\s+- (PLAN_RESTRICTED|QUOTA_EXCEEDED)$")]
    private static partial Regex GatedCode();

    [GeneratedRegex(@"\{[A-Za-z]+\}")]
    private static partial Regex Placeholder();

    // ---------- D-7, D-8, validation before reservation (R2) ----------

    [Fact]
    public async Task D7_the_per_user_creation_limit_is_429_with_retry_after_and_replays_do_not_count()
    {
        var host = await _kit.StartAsync(new Dictionary<string, string?> { ["Workspaces:Bootstrap:MaxReservationsPerWindow"] = "3" });
        var owner = await _kit.SignedInUserAsync(host);
        var other = await _kit.SignedInUserAsync(host);
        var keys = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
        foreach (var key in keys)
        {
            using var created = await CreateAsync(owner.Browser, key, Body(name: key));
            await CreatedIdAsync(created);
        }

        using (var replay = await CreateAsync(owner.Browser, keys[0], Body(name: keys[0])))
        {
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode); // a replay is not a new attempt
        }

        using (var invalid = await CreateAsync(owner.Browser, NewKey(), Body(country: "XX")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode); // validated before the limit and the reservation
        }

        using var limited = await CreateAsync(owner.Browser, NewKey());
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("RATE_LIMITED", await CodeAsync(limited));
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.FromHours(23));
        Assert.Equal(3L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));

        using var independent = await CreateAsync(other.Browser, NewKey()); // keyed by the verified user, not the client
        Assert.Equal(HttpStatusCode.Created, independent.StatusCode);
    }

    /// <summary>
    /// B8 (D-7, ADR-015 A9 R1): concurrent requests with different keys can never exceed the limit, because the per-user
    /// advisory lock serializes the count and the insert; other users are unaffected.
    /// </summary>
    [Fact]
    public async Task D7_concurrent_new_keys_never_exceed_the_per_user_limit()
    {
        var host = await _kit.StartAsync(new Dictionary<string, string?> { ["Workspaces:Bootstrap:MaxReservationsPerWindow"] = "3" });
        var owner = await _kit.SignedInUserAsync(host);
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => CreateAsync(owner.Browser, NewKey(), Body(name: $"Parallel {i}"))));
        try
        {
            Assert.Equal(3, responses.Count(static r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(7, responses.Count(static r => r.StatusCode == HttpStatusCode.TooManyRequests));
            Assert.Equal(3L, await Admin.ScalarAsync<long>(_kit.Db, "SELECT count(*) FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
            Assert.Equal(3L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task D8_a_spent_or_failed_key_is_a_permanent_409_and_never_creates_or_takes_over()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);

        var spent = NewKey();
        await WorkspaceFixtures.SeedReservationAsync(_kit.Db, owner.UserId, spent, Guid.CreateVersion7(), "pending");
        await Admin.ExecAsync(_kit.Db, "UPDATE workspace.creation_requests SET expires_at = now() - interval '1 second', lease_until = now() - interval '2 seconds' WHERE idempotency_key = $1", spent);
        using (var expired = await CreateAsync(owner.Browser, spent))
        {
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(expired));
        }

        var failed = NewKey();
        await WorkspaceFixtures.SeedReservationAsync(_kit.Db, owner.UserId, failed, Guid.CreateVersion7(), "failed");
        using (var terminal = await CreateAsync(owner.Browser, failed))
        {
            Assert.Equal(HttpStatusCode.Conflict, terminal.StatusCode);
            Assert.Equal("IDEMPOTENCY_CONFLICT", await CodeAsync(terminal));
        }

        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
        Assert.Equal("failed|pending", await Admin.ScalarAsync<string>(_kit.Db,
            "SELECT string_agg(status, '|' ORDER BY status) FROM workspace.creation_requests WHERE user_id = $1", owner.UserId));
    }

    [Theory]
    [InlineData("", "TR", "tr", "Europe/Istanbul", "name")]
    [InlineData("   ", "TR", "tr", "Europe/Istanbul", "name")]
    [InlineData("x", "tr", "tr", "Europe/Istanbul", "billingCountry")]
    [InlineData("x", "XX", "tr", "Europe/Istanbul", "billingCountry")]
    [InlineData("x", "TR", "de", "Europe/Istanbul", "locale")]
    [InlineData("x", "TR", "tr", "Asia/Istanbul", "timeZone")] // a link, not a zone.tab location
    [InlineData("x", "TR", "tr", "Mars/Olympus", "timeZone")]
    public async Task Invalid_requests_are_400_and_reserve_nothing(string name, string country, string locale, string timeZone, string field)
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);
        using var response = await CreateAsync(owner.Browser, NewKey(), Body(name, country, locale, timeZone));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await JsonAsync(response)).GetProperty("errors");
        Assert.Contains(errors.EnumerateArray(), e => e.GetProperty("field").GetString() == field);
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.creation_requests"));
    }

    [Fact]
    public async Task Missing_key_unknown_member_missing_csrf_and_wrong_origin_reserve_nothing()
    {
        var host = await _kit.StartAsync();
        var owner = await _kit.SignedInUserAsync(host);

        using (var noKey = await owner.Browser.SendAsync(HttpMethod.Post, "/workspaces", Body()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        }

        using (var shortKey = await CreateAsync(owner.Browser, "too-short"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, shortKey.StatusCode);
        }

        var forged = Body();
        forged["ownerUserId"] = Guid.CreateVersion7();
        using (var unknownMember = await CreateAsync(owner.Browser, NewKey(), forged))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknownMember.StatusCode);
        }

        using (var noCsrf = await owner.Browser.SendAsync(HttpMethod.Post, "/workspaces", Body(), withCsrf: false,
                   headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
            Assert.Equal("CSRF_INVALID", await CodeAsync(noCsrf));
        }

        using (var wrongOrigin = await owner.Browser.SendAsync(HttpMethod.Post, "/workspaces", Body(), origin: "https://evil.example",
                   headers: new Dictionary<string, string> { ["Idempotency-Key"] = NewKey() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongOrigin.StatusCode);
        }

        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.creation_requests"));
        Assert.Equal(0L, await Admin.CountAsync(_kit.Db, "workspace.workspaces"));
    }

    // ---------- the directory (ListWorkspaces) ----------

    [Fact]
    public async Task A1_the_directory_pages_in_creation_order_and_its_cursor_is_bound_to_the_caller()
    {
        var host = await _kit.StartAsync();
        var a = await _kit.SignedInUserAsync(host);
        var b = await _kit.SignedInUserAsync(host);
        var created = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            using var response = await CreateAsync(a.Browser, NewKey(), Body(name: $"Workspace {i}"));
            created.Add(await CreatedIdAsync(response));
            using var foreign = await CreateAsync(b.Browser, NewKey(), Body(name: $"Foreign {i}"));
            await CreatedIdAsync(foreign);
        }

        using var first = await a.Browser.SendAsync(HttpMethod.Get, "/workspaces?limit=2", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("no-store", first.Headers.CacheControl?.ToString());
        var page1 = await JsonAsync(first);
        Assert.Equal(["items", "nextCursor"], page1.EnumerateObject().Select(static p => p.Name));
        var items1 = page1.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["id", "name", "status", "role", "locale"], items1[0].EnumerateObject().Select(static p => p.Name));
        var cursor = page1.GetProperty("nextCursor").GetString()!;

        using var second = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces?limit=2&cursor={Uri.EscapeDataString(cursor)}", null);
        var page2 = await JsonAsync(second);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, page2.GetProperty("nextCursor").ValueKind);
        var listed = items1.Concat(page2.GetProperty("items").EnumerateArray()).Select(static e => e.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(created, listed); // exactly A's workspaces, in creation (UUIDv7) order

        using var stolen = await b.Browser.SendAsync(HttpMethod.Get, $"/workspaces?limit=2&cursor={Uri.EscapeDataString(cursor)}", null);
        Assert.Equal(HttpStatusCode.BadRequest, stolen.StatusCode);
        Assert.Equal("INVALID_CURSOR", await CodeAsync(stolen));
        using var tampered = await a.Browser.SendAsync(HttpMethod.Get, $"/workspaces?cursor={Uri.EscapeDataString(cursor[..^2] + "AA")}", null);
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        using var badLimit = await a.Browser.SendAsync(HttpMethod.Get, "/workspaces?limit=101", null);
        Assert.Equal(HttpStatusCode.BadRequest, badLimit.StatusCode);
    }

    // ---------- helpers ----------

    private Task InstallFailingTriggerAsync(string table, string condition) => Admin.ExecAsync(_kit.Db, $"""
        CREATE FUNCTION {table.Split('.')[0]}.test_fail_insert() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF {(condition.Length == 0 ? "true" : condition)} THEN RAISE EXCEPTION 'synthetic failure'; END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER test_fail_insert BEFORE INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION {table.Split('.')[0]}.test_fail_insert();
        """);

    private Task DropFailingTriggerAsync(string table) => Admin.ExecAsync(_kit.Db,
        $"DROP TRIGGER test_fail_insert ON {table}; DROP FUNCTION {table.Split('.')[0]}.test_fail_insert();");

    /// <summary>A phase C that never reaches the database (a crash or a lost connection between phases B and C).</summary>
    private sealed class CompletionFault
    {
        private int _attempts;

        public int Attempts => _attempts;

        public void Install(IServiceCollection services)
        {
            var original = services.Single(static d => d.ServiceType == typeof(ICreationReservationStore));
            services.Replace(ServiceDescriptor.Scoped<ICreationReservationStore>(sp =>
                new FailingCompletion((ICreationReservationStore)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), this)));
        }

        private sealed class FailingCompletion(ICreationReservationStore inner, CompletionFault fault) : ICreationReservationStore
        {
            public Task LockUserAsync(Guid userId, CancellationToken cancellationToken) => inner.LockUserAsync(userId, cancellationToken);

            public Task<ReservationRecord?> FindForUpdateAsync(Guid userId, string idempotencyKey, CancellationToken cancellationToken) =>
                inner.FindForUpdateAsync(userId, idempotencyKey, cancellationToken);

            public Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) => inner.NowAsync(cancellationToken);

            public Task<(int Count, DateTimeOffset? Oldest)> CountCreatedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken) =>
                inner.CountCreatedSinceAsync(userId, since, cancellationToken);

            public Task<bool> TryInsertAsync(NewReservation reservation, CancellationToken cancellationToken) => inner.TryInsertAsync(reservation, cancellationToken);

            public Task<bool> TakeOverAsync(Guid reservationId, Guid userId, Guid leaseToken, DateTimeOffset leaseUntil, CancellationToken cancellationToken) =>
                inner.TakeOverAsync(reservationId, userId, leaseToken, leaseUntil, cancellationToken);

            public Task<bool> CompleteAsync(Guid reservationId, Guid userId, Guid? leaseToken, DateTimeOffset completedAt, CancellationToken cancellationToken)
            {
                if (leaseToken is not null)
                {
                    Interlocked.Increment(ref fault._attempts);
                    throw new InvalidOperationException("synthetic lost phase C");
                }

                return inner.CompleteAsync(reservationId, userId, leaseToken, completedAt, cancellationToken);
            }
        }
    }
}
