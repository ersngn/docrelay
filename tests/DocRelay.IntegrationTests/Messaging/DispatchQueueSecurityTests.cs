using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// ADR-016 §1–§4 security matrix with the <b>real</b> <c>docrelay_scheduler</c> and <c>docrelay_app</c> logins and
/// raw SQL (settings set directly with <c>set_config</c>, as SQL injection would). Ids Q1–Q19, Q25.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class DispatchQueueSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    // Per-test database (xUnit creates a class instance per test): the dispatch queue is global by design
    // (ADR-016), so a test sees only its own pointers (D01 test infrastructure reliability).
    private IsolatedDatabase db = null!;

    private readonly Guid _wa = Guid.CreateVersion7();
    private readonly Guid _wb = Guid.CreateVersion7();
    private MessagingHarness _h = null!;
    private Guid _jobA;
    private Guid _jobB;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(DispatchQueueSecurityTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_wa);
        await _h.SeedWorkspaceAsync(_wb);
        _jobA = await AdminJobAsync(_wa);
        _jobB = await AdminJobAsync(_wb);
    }

    // Each item is disposed even if an earlier one fails; null when initialization stopped before creating it.
    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private async Task<Guid> AdminJobAsync(Guid workspace)
    {
        var job = Guid.CreateVersion7();
        await _h.AdminExecAsync("INSERT INTO messaging.jobs (id, workspace_id, job_type, resource_id, idempotency_key) VALUES ($1, $2, 'probe.noop', $1, $3)",
            job, workspace, "k-" + job.ToString("N"));
        return job;
    }

    private async Task<Guid> AdminPointerAsync(Guid workspace, Guid job, string status = "queued", int attempts = 0)
    {
        var id = Guid.CreateVersion7();
        var lease = status == "running";
        await _h.AdminExecAsync($"""
            INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, status, available_at, attempt_count, lease_token, lease_until)
            VALUES ($1, $2, $3, $4, now() - interval '1 second', $5, {(lease ? "gen_random_uuid()" : "NULL")}, {(lease ? "now() + interval '5 minutes'" : "NULL")})
            """, id, workspace, job, status, attempts);
        return id;
    }

    private async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task<PostgresException> FailsAsync(NpgsqlConnection connection, string sql, params object[] values)
    {
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql, params object[] values)
    {
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---------- Q1–Q5: the scheduler role ----------

    [Fact]
    public async Task Q1_scheduler_role_has_exactly_the_documented_attributes()
    {
        await using var admin = await OpenAsync(db.AdminConnectionString);
        Assert.Equal(1L, await ScalarAsync(admin, """
            SELECT count(*) FROM pg_roles r WHERE r.rolname = 'docrelay_scheduler' AND r.rolcanlogin
              AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb
              AND NOT r.rolreplication AND NOT r.rolinherit
              AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid OR m.roleid = r.oid)
              AND NOT EXISTS (SELECT 1 FROM pg_class c WHERE c.relowner = r.oid)
              AND NOT EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspowner = r.oid)
              AND has_database_privilege(r.oid, current_database(), 'CONNECT')
              AND NOT has_database_privilege(r.oid, current_database(), 'CREATE')
              AND NOT has_database_privilege(r.oid, current_database(), 'TEMP')
            """));
    }

    /// <summary>
    /// Q2, amended by ADR-016 Amendment A1 (U01 BF-4/BF-4b): on the three catch-up tables the scheduler holds only the listed
    /// metadata columns, so every payload, correlation, error, attempt and time column is refused; writes and every other
    /// tenant table stay refused.
    /// </summary>
    [Theory]
    [InlineData("SELECT payload FROM messaging.jobs")]
    [InlineData("SELECT last_error_code FROM messaging.jobs")]
    [InlineData("SELECT resource_id FROM messaging.jobs")]
    [InlineData("SELECT attempt_fence FROM messaging.jobs")]
    [InlineData("SELECT payload FROM messaging.outbox_messages")]
    [InlineData("SELECT correlation_id FROM messaging.outbox_messages")]
    [InlineData("SELECT aggregate_id FROM messaging.outbox_messages")]
    [InlineData("SELECT created_at FROM messaging.outbox_messages")]
    [InlineData("SELECT id FROM messaging.inbox_messages")]
    [InlineData("SELECT processed_at FROM messaging.inbox_messages")]
    [InlineData("INSERT INTO messaging.inbox_messages (workspace_id, consumer, message_id) VALUES (gen_random_uuid(), 'audit.recorder', gen_random_uuid())")]
    [InlineData("DELETE FROM messaging.outbox_messages")]
    [InlineData("UPDATE messaging.outbox_messages SET status = 'dead'")]
    [InlineData("SELECT count(*) FROM messaging.idempotency_requests")]
    [InlineData("SELECT count(*) FROM workspace.workspaces")]
    [InlineData("UPDATE messaging.jobs SET status = 'dead'")]
    [InlineData("SELECT count(*) FROM tenancy_probe.parents")]
    public async Task Q2_scheduler_cannot_touch_tenant_or_registry_tables(string sql)
    {
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);
        var error = await FailsAsync(scheduler, sql);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Theory]
    [InlineData("INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id) VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid())")]
    [InlineData("DELETE FROM messaging.dispatch_queue")]
    [InlineData("UPDATE messaging.dispatch_queue SET workspace_hint_id = gen_random_uuid()")]
    [InlineData("UPDATE messaging.dispatch_queue SET job_id = gen_random_uuid()")]
    [InlineData("TRUNCATE messaging.dispatch_queue")]
    public async Task Q3_scheduler_cannot_insert_delete_or_rebind_pointers(string sql)
    {
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);
        var error = await FailsAsync(scheduler, sql);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Q4_scheduler_settings_have_no_effect_on_visibility()
    {
        await AdminPointerAsync(_wa, _jobA);
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);
        var without = await ScalarAsync(scheduler, "SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = ANY ($1)", new[] { _wa, _wb });
        await using var tx = await scheduler.BeginTransactionAsync(Ct);
        await using (var set = new NpgsqlCommand("SELECT set_config('app.workspace_id', $1, true), set_config('app.user_id', $1, true)", scheduler, tx))
        {
            set.Parameters.Add(new NpgsqlParameter { Value = _wb.ToString() });
            await set.ExecuteNonQueryAsync(Ct);
        }

        await using var count = new NpgsqlCommand("SELECT count(*) FROM messaging.dispatch_queue WHERE workspace_hint_id = ANY ($1)", scheduler, tx);
        count.Parameters.Add(new NpgsqlParameter { Value = new[] { _wa, _wb } });
        Assert.Equal(without, Convert.ToInt64(await count.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1L, without);
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("dead")]
    [InlineData("cancelled")]
    public async Task Q5_terminal_pointers_are_visible_metadata_but_not_updatable(string terminal)
    {
        var pointer = await AdminPointerAsync(_wa, _jobA, terminal);
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);

        Assert.Equal(1L, await ScalarAsync(scheduler, "SELECT count(*) FROM messaging.dispatch_queue WHERE id = $1", pointer));
        Assert.Equal(0L, await ScalarAsync(scheduler, "WITH u AS (UPDATE messaging.dispatch_queue SET available_at = now() WHERE id = $1 RETURNING 1) SELECT count(*) FROM u", pointer));
        Assert.DoesNotContain(await _h.Queue.ClaimEligibleAsync(Ct), p => p.PointerId == pointer);
    }

    // ---------- Q6–Q10: runtime enqueue and the database binding ----------

    private async Task<NpgsqlConnection> RuntimeInScopeAsync(Guid scope, Func<NpgsqlConnection, NpgsqlTransaction, Task> work)
    {
        var connection = await OpenAsync(db.RuntimeConnectionString);
        var tx = await connection.BeginTransactionAsync(Ct);
        await using (var set = new NpgsqlCommand("SELECT set_config('app.workspace_id', $1, true)", connection, tx))
        {
            set.Parameters.Add(new NpgsqlParameter { Value = scope.ToString() });
            await set.ExecuteNonQueryAsync(Ct);
        }

        await work(connection, tx);
        return connection;
    }

    private static async Task<PostgresException> EnqueueFailsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid hint, Guid job)
    {
        await using var insert = new NpgsqlCommand("INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, available_at, max_attempts) VALUES ($1, $2, $3, now(), 8)", c, tx);
        insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        insert.Parameters.Add(new NpgsqlParameter { Value = hint });
        insert.Parameters.Add(new NpgsqlParameter { Value = job });
        return await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync(Ct));
    }

    [Fact]
    public async Task Q6_runtime_enqueues_only_for_its_own_scope()
    {
        await using (await RuntimeInScopeAsync(_wa, async (c, tx) =>
        {
            await using var ok = new NpgsqlCommand("INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, available_at, max_attempts) VALUES ($1, $2, $3, now(), 8)", c, tx);
            ok.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            ok.Parameters.Add(new NpgsqlParameter { Value = _wa });
            ok.Parameters.Add(new NpgsqlParameter { Value = _jobA });
            Assert.Equal(1, await ok.ExecuteNonQueryAsync(Ct));
        }))
        {
        }

        await using (await RuntimeInScopeAsync(_wa, async (c, tx) =>
        {
            var error = await EnqueueFailsAsync(c, tx, _wb, _jobB);
            Assert.Equal("42501", error.SqlState); // new row violates row-level security policy (WITH CHECK)
        }))
        {
        }
    }

    [Fact]
    public async Task Q7_Q8_cross_tenant_or_unknown_pointers_violate_the_binding_foreign_keys()
    {
        await using (await RuntimeInScopeAsync(_wa, async (c, tx) =>
        {
            var error = await EnqueueFailsAsync(c, tx, _wa, _jobB); // (WA, job of WB)
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
            Assert.Equal("fk_dispatch_queue_job", error.ConstraintName);
        }))
        {
        }

        await using (await RuntimeInScopeAsync(_wa, async (c, tx) =>
        {
            var error = await EnqueueFailsAsync(c, tx, _wa, Guid.CreateVersion7()); // non-existent job
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        }))
        {
        }
    }

    [Theory]
    [InlineData("SELECT count(*) FROM messaging.dispatch_queue")]
    [InlineData("UPDATE messaging.dispatch_queue SET status = 'cancelled'")]
    [InlineData("DELETE FROM messaging.dispatch_queue")]
    [InlineData("INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, status) VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'running')")]
    [InlineData("INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id, attempt_count) VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 3)")]
    public async Task Q9_runtime_cannot_read_modify_or_preclaim_pointers(string sql)
    {
        await using var runtime = await OpenAsync(db.RuntimeConnectionString);
        var error = await FailsAsync(runtime, sql);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Q10_forged_hint_cannot_exist_and_a_mismatched_claim_is_not_authorized()
    {
        var pointer = await AdminPointerAsync(_wa, _jobA);
        // Even the administrator cannot re-point a pointer at another workspace: the composite FK rejects it.
        var forged = await Assert.ThrowsAsync<PostgresException>(() =>
            _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET workspace_hint_id = $2 WHERE id = $1", pointer, _wb));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, forged.SqlState);

        var claim = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.PointerId == pointer);
        Assert.True(await _h.Queue.IsHeldAsync(claim, Ct));
        Assert.False(await _h.Queue.IsHeldAsync(claim with { WorkspaceHintId = _wb }, Ct)); // scope_mismatch
        Assert.False(await _h.Queue.IsHeldAsync(claim with { JobId = _jobB }, Ct));
        Assert.False(await _h.Queue.IsHeldAsync(claim with { LeaseToken = Guid.NewGuid() }, Ct));
    }

    // ---------- Q11, Q13, Q18, Q19, Q25: claims and transitions with real scheduler credentials ----------

    [Fact]
    public async Task Q11_concurrent_claims_are_disjoint()
    {
        for (var i = 0; i < 6; i++)
        {
            await AdminPointerAsync(_wa, await AdminJobAsync(_wa));
        }

        await using var second = MessagingHarness.Create(db);
        var claims = await Task.WhenAll(_h.Queue.ClaimEligibleAsync(Ct), second.Queue.ClaimEligibleAsync(Ct));
        var ids = claims.SelectMany(c => c.Where(p => p.WorkspaceHintId == _wa).Select(p => p.PointerId)).ToList();

        Assert.Equal(6, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(claims.SelectMany(c => c), p => Assert.Equal(1, p.Attempt));
    }

    [Fact]
    public async Task Q13_renewal_extends_a_held_lease_and_fails_once_lost()
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == _jobA);

        Assert.True(await _h.Queue.RenewAsync(claim, Ct));
        await _h.ExpireLeasesAsync(_wa);
        var reclaim = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == _jobA);
        Assert.False(await _h.Queue.RenewAsync(claim, Ct));
        Assert.True(await _h.Queue.RenewAsync(reclaim, Ct));
    }

    // ---------- Q13 as amended by ADR-016 Amendment A3 (N01-R1): a renewal never shortens a lease ----------

    private static readonly TimeSpan TwoHours = TimeSpan.FromHours(2);

    /// <summary>The pointer as stored, read by the administrator: exact lease end, token, attempts and status.</summary>
    private async Task<(DateTime? LeaseUntil, Guid? Token, int Attempts, string Status)> StoredAsync(Guid pointer)
    {
        await using var admin = await OpenAsync(db.AdminConnectionString);
        await using var command = new NpgsqlCommand("SELECT lease_until, lease_token, attempt_count, status FROM messaging.dispatch_queue WHERE id = $1", admin);
        command.Parameters.Add(new NpgsqlParameter { Value = pointer });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return (reader.IsDBNull(0) ? null : reader.GetDateTime(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3));
    }

    private Task<long> LeaseSecondsLeftAsync(Guid pointer) =>
        _h.AdminScalarAsync("SELECT extract(epoch FROM lease_until - now())::bigint FROM messaging.dispatch_queue WHERE id = $1", pointer);

    private async Task<ClaimedPointer> ClaimJobAAsync() => (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == _jobA);

    /// <summary>A heartbeat that the server runs only after a two-hour hold was confirmed: it succeeds, and changes nothing.</summary>
    [Fact]
    public async Task Q13_an_ordinary_renewal_cannot_shorten_a_confirmed_hold()
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = await ClaimJobAAsync();
        Assert.True(await _h.Queue.RenewAsync(claim, TwoHours, Ct));
        var held = await StoredAsync(claim.PointerId);

        Assert.True(await _h.Queue.RenewAsync(claim, Ct)); // one row is still affected: the lease is held, not lost

        Assert.Equal(held, await StoredAsync(claim.PointerId));
        Assert.InRange(await LeaseSecondsLeftAsync(claim.PointerId), 7100, 7200);
    }

    /// <summary>The same in a real race: the ordinary renewal is already waiting in the server for the row while the hold is still uncommitted,
    /// and is computed from the row the hold left.</summary>
    [Fact]
    public async Task Q13_an_ordinary_renewal_that_waits_for_a_concurrent_hold_does_not_shorten_it()
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = await ClaimJobAAsync();
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);
        await using var holding = await scheduler.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand("UPDATE messaging.dispatch_queue SET lease_until = now() + interval '2 hours' WHERE id = $1 AND lease_token = $2 AND status = 'running'", scheduler, holding))
        {
            hold.Parameters.Add(new NpgsqlParameter { Value = claim.PointerId });
            hold.Parameters.Add(new NpgsqlParameter { Value = claim.LeaseToken });
            Assert.Equal(1, await hold.ExecuteNonQueryAsync(Ct));
        }

        var late = _h.Queue.RenewAsync(claim, Ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await _h.AdminScalarAsync("""
                   SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_scheduler'
                     AND wait_event_type = 'Lock' AND query ILIKE '%SET lease_until%'
                   """) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the renewal never waited for the hold");
            await Task.Delay(20, Ct);
        }

        await holding.CommitAsync(Ct);

        Assert.True(await late);
        Assert.InRange(await LeaseSecondsLeftAsync(claim.PointerId), 7100, 7200);
    }

    /// <summary>Fencing is unchanged: a renewal of any length with a replaced token affects no row and leaves the newer claim as it is.</summary>
    [Fact]
    public async Task Q13_a_stale_token_can_neither_extend_nor_shorten_a_newer_claim()
    {
        await AdminPointerAsync(_wa, _jobA);
        var stale = await ClaimJobAAsync();
        await _h.ExpireLeasesAsync(_wa);
        var current = await ClaimJobAAsync();
        var stored = await StoredAsync(current.PointerId);
        Assert.Equal((current.LeaseToken, 2), (stored.Token!.Value, stored.Attempts));

        Assert.False(await _h.Queue.RenewAsync(stale, Ct));
        Assert.False(await _h.Queue.RenewAsync(stale, TwoHours, Ct));
        Assert.Equal(stored, await StoredAsync(current.PointerId));

        Assert.True(await _h.Queue.RenewAsync(current, TwoHours, Ct)); // the control: the current token does change it
        Assert.NotEqual(stored, await StoredAsync(current.PointerId));
    }

    /// <summary>An ordinary renewal still extends a running lease to its full length, and revives one that ran out and nobody took.</summary>
    [Theory]
    [InlineData("10 seconds")]
    [InlineData("-10 seconds")]
    public async Task Q13_an_ordinary_renewal_still_extends_a_shorter_lease(string left)
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = await ClaimJobAAsync();
        await _h.AdminExecAsync($"UPDATE messaging.dispatch_queue SET lease_until = now() + interval '{left}' WHERE id = $1", claim.PointerId);

        Assert.True(await _h.Queue.RenewAsync(claim, Ct));

        Assert.InRange(await LeaseSecondsLeftAsync(claim.PointerId), 110, 120); // the ordinary two minutes
    }

    /// <summary>Only a renewal keeps the longer lease. A retry or a completion ends a hold, and the next claim, eligible or exhausted, starts
    /// with the ordinary lease; none of their statements changed.</summary>
    [Fact]
    public async Task Q13_a_hold_ends_with_retry_completion_and_the_next_claim()
    {
        var pointer = await AdminPointerAsync(_wa, _jobA);
        var first = await ClaimJobAAsync();
        Assert.True(await _h.Queue.RenewAsync(first, TwoHours, Ct));
        Assert.True(await _h.Queue.RetryAsync(first, TimeSpan.Zero, Ct));
        Assert.Equal((null, null, 1, "queued"), await StoredAsync(pointer));
        Assert.False(await _h.Queue.RenewAsync(first, Ct)); // a late heartbeat after the retry affects nothing

        var second = await ClaimJobAAsync();
        Assert.Equal(2, second.Attempt);
        Assert.InRange(await LeaseSecondsLeftAsync(pointer), 110, 120);
        Assert.True(await _h.Queue.RenewAsync(second, TwoHours, Ct));

        // The last attempt's hold runs out: the exhausted claim takes it over with the ordinary lease and completes it.
        await _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET attempt_count = max_attempts, lease_until = now() - interval '1 second' WHERE id = $1", pointer);
        var exhausted = Assert.Single(await _h.Queue.ClaimExhaustedAsync(Ct), p => p.PointerId == pointer);
        Assert.InRange(await LeaseSecondsLeftAsync(pointer), 110, 120);
        Assert.False(await _h.Queue.RenewAsync(second, TwoHours, Ct));
        Assert.True(await _h.Queue.RenewAsync(exhausted, TwoHours, Ct));
        Assert.True(await _h.Queue.CompleteAsync(exhausted, JobStatus.Dead, Ct));
        Assert.Equal((null, null, 8, "dead"), await StoredAsync(pointer));
    }

    [Theory]
    [InlineData(JobStatus.Succeeded)]
    [InlineData(JobStatus.Dead)]
    [InlineData(JobStatus.Cancelled)]
    public async Task Q18_terminal_completion_works_with_real_scheduler_credentials(JobStatus terminal)
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == _jobA);

        Assert.False(await _h.Queue.CompleteAsync(claim with { LeaseToken = Guid.NewGuid() }, terminal, Ct));
        Assert.True(await _h.Queue.CompleteAsync(claim, terminal, Ct));
        Assert.Equal(JobStatuses.ToWire(terminal), await _h.PointerStatusAsync(_jobA));

        // The same transition with RETURNING, as the scheduler (new row must be visible under the SELECT policy).
        var other = await AdminJobAsync(_wa);
        await AdminPointerAsync(_wa, other);
        var claim2 = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == other);
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);
        Assert.Equal(1L, await ScalarAsync(scheduler, """
            WITH u AS (UPDATE messaging.dispatch_queue SET status = $3, lease_token = NULL, lease_until = NULL
                       WHERE id = $1 AND lease_token = $2 AND status = 'running' RETURNING id, status)
            SELECT count(*) FROM u
            """, claim2.PointerId, claim2.LeaseToken, JobStatuses.ToWire(terminal)));
    }

    [Fact]
    public async Task Q19_retry_works_and_the_attempt_cap_is_enforced()
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == _jobA);
        Assert.True(await _h.Queue.RetryAsync(claim, TimeSpan.FromMinutes(5), Ct));
        Assert.Equal("queued", await _h.PointerStatusAsync(_jobA));
        Assert.DoesNotContain(await _h.Queue.ClaimEligibleAsync(Ct), p => p.JobId == _jobA); // available_at in the future

        // A queued pointer with no attempt left is impossible (CHECK); the retry at the cap is refused.
        var capped = await AdminJobAsync(_wa);
        var cappedPointer = await AdminPointerAsync(_wa, capped, "running", attempts: 8);
        var queuedAtCap = await Assert.ThrowsAsync<PostgresException>(() =>
            _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET status = 'queued', lease_token = NULL, lease_until = NULL WHERE id = $1", cappedPointer));
        Assert.Equal(PostgresErrorCodes.CheckViolation, queuedAtCap.SqlState);
        await using var scheduler = await OpenAsync(db.SchedulerConnectionString);
        Assert.Equal(0L, await ScalarAsync(scheduler, """
            WITH u AS (UPDATE messaging.dispatch_queue SET status = 'queued', available_at = now(), lease_token = NULL, lease_until = NULL
                       WHERE id = $1 AND status = 'running' AND attempt_count < max_attempts RETURNING 1) SELECT count(*) FROM u
            """, cappedPointer));
    }

    [Fact]
    public async Task Q25_a_lease_inside_the_margin_fails_verification()
    {
        await AdminPointerAsync(_wa, _jobA);
        var claim = (await _h.Queue.ClaimEligibleAsync(Ct)).Single(p => p.JobId == _jobA);
        Assert.True(await _h.Queue.IsHeldAsync(claim, Ct));

        await _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET lease_until = now() + interval '10 seconds' WHERE id = $1", claim.PointerId);

        Assert.False(await _h.Queue.IsHeldAsync(claim, Ct)); // margin is lease/3 = 40 s by default
    }

    // ---------- Q15: connection isolation ----------

    [Fact]
    public async Task Q15_scheduler_and_runtime_data_sources_refuse_each_others_credentials_and_preset_settings()
    {
        await using (var wrong = SchedulerDataSource.Create(db.RuntimeConnectionString))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await wrong.DataSource.OpenConnectionAsync(Ct));
        }

        await using (var wrong = RuntimeDataSource.Create(db.SchedulerConnectionString))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await wrong.DataSource.OpenConnectionAsync(Ct));
        }

        var preset = new NpgsqlConnectionStringBuilder(db.SchedulerConnectionString) { Options = $"-c app.workspace_id={_wa}" };
        await using (var presetSource = SchedulerDataSource.Create(preset.ConnectionString))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await presetSource.DataSource.OpenConnectionAsync(Ct));
        }

        await using var scheduler = _h.Worker.GetRequiredService<SchedulerDataSource>().DataSource.CreateConnection();
        await scheduler.OpenAsync(Ct);
        Assert.Equal(DatabaseRoles.Scheduler, (string)(await new NpgsqlCommand("SELECT session_user", scheduler).ExecuteScalarAsync(Ct))!);
    }
}
