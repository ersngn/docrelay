using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.Contacts.Application.Contacts;
using DocRelay.Contacts.Domain.Contacts;
using DocRelay.Contacts.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using DocRelay.Workspaces.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Contacts.ContactTestKit;

namespace DocRelay.IntegrationTests.Contacts;

/// <summary>
/// C01 concurrency, race, fault and idempotency-boundary rows of the adopted matrix (design §5.4, §5.5, §7, §11; owner decisions 2
/// and 3). Every wait is observed in <c>pg_locks</c>/<c>pg_stat_activity</c> (deterministic gates held by the administrator
/// connection), never assumed from timing. The API runs as <c>docrelay_app</c>/<c>docrelay_control</c> on PostgreSQL 17.8.
/// </summary>
public sealed class ContactConcurrencyTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly ContextCommands _commands = new();
    private ContactTestKit _kit = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _kit = await ContactTestKit.CreateAsync(fixture, nameof(ContactConcurrencyTests),
            new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace", ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning" },
            services =>
            {
                services.ConfigureDbContext<ContactsDbContext>(o => o.AddInterceptors(_commands));
                services.ConfigureDbContext<WorkspacesDbContext>(o => o.AddInterceptors(_commands));
            });

    public ValueTask DisposeAsync() => _kit.DisposeAsync();

    // ---------- gates ----------

    /// <summary>An administrator transaction that takes a competing lock and stays open until the test ends it.</summary>
    private sealed class Gate(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlConnection Connection => connection;

        public async Task<int> PidAsync() => (int)(await ScalarAsync("SELECT pg_backend_pid()"))!;

        public async Task<int> ExecAsync(string sql, params object[] values)
        {
#pragma warning disable CA2100 // test-only constant statements; values are bind parameters
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            return await command.ExecuteNonQueryAsync(Ct);
        }

        public async Task<object?> ScalarAsync(string sql)
        {
#pragma warning disable CA2100
            await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
            return await command.ExecuteScalarAsync(Ct);
        }

        public Task CommitAsync() => transaction.CommitAsync(Ct);

        public Task RollbackAsync() => transaction.RollbackAsync(Ct);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private async Task<Gate> GateAsync(string sql, params object[] values)
    {
        var connection = await _kit.OpenAdminAsync();
        var transaction = await connection.BeginTransactionAsync(Ct);
        var gate = new Gate(connection, transaction);
        // Never the deadlock victim: only the API session (database default 1 s) runs the deadlock check (architect r2-m2).
        await gate.ExecAsync("SET LOCAL deadlock_timeout = '10min'");
        if (sql.Length > 0)
        {
            await gate.ExecAsync(sql, values);
        }

        return gate;
    }

    /// <summary>The pid of the first API (<c>docrelay_app</c>) session waiting on a lock, once one is.</summary>
    private async Task<int> BlockedAppPidAsync(int count = 1)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            var pids = await Admin.ColumnAsync<int>(_kit.Db, """
                SELECT pid FROM pg_stat_activity
                WHERE datname = current_database() AND usename = 'docrelay_app' AND wait_event_type = 'Lock' ORDER BY backend_start, pid
                """);
            if (pids.Count >= count)
            {
                return pids[0];
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"fewer than {count} API sessions ever waited on a lock");
        return 0;
    }

    private async Task WaitBlockedByAsync(int waiterPid, int holderPid)
    {
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            if (await Admin.ScalarAsync<bool>(_kit.Db, "SELECT $2 = ANY(pg_blocking_pids($1))", waiterPid, holderPid))
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"backend {waiterPid} was never blocked by {holderPid}");
    }

    private Task<int> UpdateLocks(Guid contactId) => Task.FromResult(_commands.Count(c => c.Context == nameof(ContactsDbContext)
        && c.Sql.Contains("FOR UPDATE", StringComparison.Ordinal) && c.Sql.Contains("id = @p1", StringComparison.Ordinal)));

    private const string LockContact = "SELECT 1 FROM contacts.contacts WHERE id = $1 FOR UPDATE";

    // ---------- DUP-01, DUP-09, CONC-04 (unique-index waits; I-4, I-8 as restated) ----------

    [Fact]
    public async Task DUP_01_a_create_waits_for_an_uncommitted_twin_then_conflicts_or_succeeds()
    {
        const string Insert = """
            INSERT INTO contacts.contacts (id, workspace_id, type, display_name, search_key, email, email_normalized, locale, version, created_at, updated_at)
            VALUES ($1, $2, 'person', 'Twin', 'twin', $3, $3, 'en', 1, now(), now())
            """;
        foreach (var commit in new[] { true, false })
        {
            var before = await _kit.EffectsAsync();
            var twin = commit ? "twin-commit@example.test" : "twin-rollback@example.test";
            await using var gate = await GateAsync(Insert, Guid.CreateVersion7(), _kit.WorkspaceId, twin);
            var create = _kit.CreateAsync(_kit.Owner.Browser, Body(email: twin.ToUpperInvariant()));
            await WaitBlockedByAsync(await BlockedAppPidAsync(), await gate.PidAsync());
            if (commit)
            {
                await gate.CommitAsync();
                using var conflict = await create;
                Assert.Equal("DUPLICATE_CONTACT", await CodeAsync(conflict));
                Assert.Equal((before.Contacts + 1, before.Audits, before.Keys), await _kit.EffectsAsync()); // only the twin; no receipt or audit
            }
            else
            {
                await gate.RollbackAsync();
                using var created = await create;
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            }
        }
    }

    [Fact]
    public async Task DUP_09_CONC_04_a_write_waits_for_the_holders_archive_and_its_clock_precedes_the_wait()
    {
        foreach (var commit in new[] { true, false })
        {
            var email = $"holder-{commit}@example.test";
            var (holder, _) = await _kit.ContactAsync(email: email);
            var (other, otherTag) = await _kit.ContactAsync(email: $"other-{commit}@example.test");
            await using var gate = await GateAsync("UPDATE contacts.contacts SET archived_at = now(), version = version + 1 WHERE id = $1", holder);
            var update = _kit.PatchAsync(_kit.Owner.Browser, other, new Dictionary<string, object?> { ["email"] = email }, otherTag);
            await WaitBlockedByAsync(await BlockedAppPidAsync(), await gate.PidAsync());
            var released = new DateTimeOffset(DateTime.SpecifyKind((DateTime)(await gate.ScalarAsync("SELECT clock_timestamp()"))!, DateTimeKind.Utc));
            if (commit)
            {
                await gate.CommitAsync();
                using var updated = await update;
                Assert.Equal(HttpStatusCode.OK, updated.StatusCode); // the holder's archive committed: no conflict
                var updatedAt = await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, "SELECT updated_at FROM contacts.contacts WHERE id = $1", other);
                Assert.True(updatedAt < released, "CONC-04: the timestamp was read before the unique-index wait (I-8, owner decision 3)");
            }
            else
            {
                await gate.RollbackAsync();
                using var conflict = await update;
                Assert.Equal("DUPLICATE_CONTACT", await CodeAsync(conflict)); // the holder stayed active
                Assert.Equal(1L, await _kit.VersionAsync(other));
            }
        }
    }

    /// <summary>CONC-04 and DUP-09 for Create and Restore: they also wait on the holder's in-progress archive, succeed when it
    /// commits, and their timestamp precedes the wait (I-8 as restated, owner decision 3).</summary>
    [Fact]
    public async Task DUP_09_CONC_04_create_and_restore_wait_for_the_holder_and_read_the_clock_before_the_wait()
    {
        // Create
        var (holder, _) = await _kit.ContactAsync(email: "hold-create@example.test");
        await using (var gate = await GateAsync("UPDATE contacts.contacts SET archived_at = now(), version = version + 1 WHERE id = $1", holder))
        {
            var create = _kit.CreateAsync(_kit.Owner.Browser, Body(email: "hold-create@example.test"));
            await WaitBlockedByAsync(await BlockedAppPidAsync(), await gate.PidAsync());
            var released = new DateTimeOffset(DateTime.SpecifyKind((DateTime)(await gate.ScalarAsync("SELECT clock_timestamp()"))!, DateTimeKind.Utc));
            await gate.CommitAsync();
            using var created = await create;
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
            Assert.True(await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, "SELECT created_at FROM contacts.contacts WHERE id = $1", id) < released);
        }

        // Restore: X (archived) takes back an email whose active holder H is being archived.
        var (x, xTag) = await _kit.ContactAsync(email: "hold-restore@example.test");
        using (var archived = await _kit.ArchiveAsync(_kit.Owner.Browser, x, xTag))
        {
            xTag = ETag(archived);
        }

        var (h, _) = await _kit.ContactAsync(email: "hold-restore@example.test");
        await using (var gate = await GateAsync("UPDATE contacts.contacts SET archived_at = now(), version = version + 1 WHERE id = $1", h))
        {
            var restore = _kit.RestoreAsync(_kit.Owner.Browser, x, xTag);
            await WaitBlockedByAsync(await BlockedAppPidAsync(), await gate.PidAsync());
            var released = new DateTimeOffset(DateTime.SpecifyKind((DateTime)(await gate.ScalarAsync("SELECT clock_timestamp()"))!, DateTimeKind.Utc));
            await gate.CommitAsync();
            using var restored = await restore;
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            Assert.True(await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, "SELECT updated_at FROM contacts.contacts WHERE id = $1", x) < released);
        }
    }

    // ---------- CONC-02, CONC-03, CONC-05 (row lock; I-8) ----------

    [Fact]
    public async Task CONC_02_03_two_updates_with_one_etag_serialize_and_the_clock_follows_the_row_lock_wait()
    {
        var (id, etag) = await _kit.ContactAsync();
        await using var gate = await GateAsync(LockContact, id);
        var first = _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "First" }, etag);
        var second = _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Second" }, etag);
        await BlockedAppPidAsync(count: 2);
        var released = new DateTimeOffset(DateTime.SpecifyKind((DateTime)(await gate.ScalarAsync("SELECT clock_timestamp()"))!, DateTimeKind.Utc));
        await gate.RollbackAsync();

        using var a = await first;
        using var b = await second;
        Assert.Equal([HttpStatusCode.OK, (HttpStatusCode)412], new[] { a.StatusCode, b.StatusCode }.Order());
        Assert.Equal(2L, await _kit.VersionAsync(id));
        var updatedAt = await Admin.ScalarAsync<DateTimeOffset>(_kit.Db, "SELECT updated_at FROM contacts.contacts WHERE id = $1", id);
        Assert.True(updatedAt >= released, "CONC-03: the clock is read after the contact-row lock wait");
    }

    [Fact]
    public async Task CONC_05_archive_and_update_racing_on_one_etag_leave_exactly_one_winner()
    {
        var (id, etag) = await _kit.ContactAsync();
        await using var gate = await GateAsync(LockContact, id);
        var archive = _kit.ArchiveAsync(_kit.Owner.Browser, id, etag);
        var update = _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag);
        await BlockedAppPidAsync(count: 2);
        await gate.RollbackAsync();
        using var a = await archive;
        using var u = await update;
        Assert.Equal([HttpStatusCode.OK, (HttpStatusCode)412], new[] { a.StatusCode, u.StatusCode }.Order());
        Assert.Equal(2L, await _kit.VersionAsync(id));
        Assert.Equal(2, (await _kit.AuditActionsAsync(id)).Count); // created + exactly one change
    }

    // ---------- CONC-07, CONC-07b (deadlocks; owner decision 2; victim pinned, r2-m2) ----------

    [Fact]
    public async Task CONC_07_a_deadlock_through_the_membership_lock_is_a_500_with_full_rollback_and_no_retry()
    {
        var (id, etag) = await _kit.ContactAsync();
        var auditsBefore = (await _kit.AuditActionsAsync(id)).Count;
        await using var gate = await GateAsync(LockContact, id);
        _commands.Clear();
        var request = _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Deadlock" }, etag);
        var requestPid = await BlockedAppPidAsync();
        await WaitBlockedByAsync(requestPid, await gate.PidAsync());

        // The request holds FOR SHARE on its membership (RS-37) and waits for the contact row; the gate now wants that membership.
        var gateWait = gate.ExecAsync("SELECT 1 FROM workspace.memberships WHERE workspace_id = $1 AND user_id = $2 FOR UPDATE",
            _kit.WorkspaceId, _kit.Owner.UserId);
        using (var response = await request)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var problem = await JsonAsync(response);
            Assert.Equal("INTERNAL_ERROR", problem.GetProperty("code").GetString());
            Assert.DoesNotContain("deadlock", problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        await gateWait; // the gate was not the victim: its lock request completed (it would have thrown 40P01 otherwise)
        await gate.RollbackAsync();
        Assert.Equal(1, await UpdateLocks(id)); // RS-39 ran once: no retry
        Assert.Equal(1L, await _kit.VersionAsync(id));
        Assert.Equal(auditsBefore, (await _kit.AuditActionsAsync(id)).Count);
        Assert.Contains(_kit.Workspaces.Session.Logs.Events, static e =>
            Chain(e.Exception).OfType<PostgresException>().Any(static p => p.SqlState == PostgresErrorCodes.DeadlockDetected));
    }

    [Fact]
    public async Task CONC_07b_crossing_unique_index_waits_are_a_500_never_duplicate_contact_and_roll_back_completely()
    {
        var (a, aTag) = await _kit.ContactAsync(email: "swap-a@example.test", displayName: "Sentinel Swap Alpha");
        var (b, _) = await _kit.ContactAsync(email: "swap-b@example.test");
        var (c, _) = await _kit.ContactAsync(email: "swap-c@example.test");
        var before = await _kit.EffectsAsync();
        await using var gate = await GateAsync(
            "UPDATE contacts.contacts SET email = 'swap-x@example.test', email_normalized = 'swap-x@example.test' WHERE id = $1", b);
        var request = _kit.PatchAsync(_kit.Owner.Browser, a, new Dictionary<string, object?> { ["email"] = "swap-b@example.test" }, aTag);
        await WaitBlockedByAsync(await BlockedAppPidAsync(), await gate.PidAsync()); // T waits on G's old index entry for b

        // G now writes T's old email: it waits on T, closing the cycle. T's deadlock check runs first (G's is disabled).
        var gateWait = gate.ExecAsync("UPDATE contacts.contacts SET email = 'swap-a@example.test', email_normalized = 'swap-a@example.test' WHERE id = $1", c);
        using (var response = await request)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("INTERNAL_ERROR", await CodeAsync(response)); // never DUPLICATE_CONTACT
        }

        var gateOutcome = await Record.ExceptionAsync(() => gateWait);
        Assert.False(gateOutcome is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected }, "the gate must not be the deadlock victim");
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(gateOutcome).SqlState); // A kept swap-a
        await gate.RollbackAsync();

        Assert.Equal(1L, await _kit.VersionAsync(a));
        Assert.Equal("swap-a@example.test", await Admin.ScalarAsync<string>(_kit.Db, "SELECT email FROM contacts.contacts WHERE id = $1", a));
        Assert.Equal(before, await _kit.EffectsAsync());
        Assert.Contains(_kit.Workspaces.Session.Logs.Events, static e =>
            Chain(e.Exception).OfType<PostgresException>().Any(static p => p.SqlState == PostgresErrorCodes.DeadlockDetected));

        // PII-01 on the 40P01 path: no email, display name or parameter value in any captured log text (details are redacted).
        var texts = _kit.Workspaces.Session.Logs.Events.SelectMany(static e => new[] { e.Message, e.Exception?.ToString() ?? "" }.Concat(e.Fields.Values)).ToList();
        foreach (var sentinel in new[] { "swap-a@example.test", "swap-b@example.test", "swap-x", "Sentinel Swap Alpha" })
        {
            Assert.DoesNotContain(texts, t => t.Contains(sentinel, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ---------- RACE-01, RACE-02, RACE-03 (I-9) ----------

    [Fact]
    public async Task RACE_01_a_revocation_waits_for_a_mutation_that_holds_its_membership_share_lock()
    {
        var (id, etag) = await _kit.ContactAsync();
        await using var gate = await GateAsync(LockContact, id);
        var request = _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "Before revocation" }, etag);
        var requestPid = await BlockedAppPidAsync(); // it already holds FOR SHARE on the membership and waits at RS-39

        await using var revocation = await GateAsync("");
        var revocationPid = await revocation.PidAsync(); // before the blocking statement: one command at a time per connection
        var revoke = revocation.ExecAsync("UPDATE workspace.memberships SET status = 'removed' WHERE workspace_id = $1 AND user_id = $2",
            _kit.WorkspaceId, _kit.Owner.UserId);
        await WaitBlockedByAsync(revocationPid, requestPid);

        await gate.RollbackAsync();
        using (var response = await request)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); // completed before the revocation could commit
        }

        Assert.Equal(1, await revoke);
        await revocation.CommitAsync();
        Assert.Equal("Before revocation", await Admin.ScalarAsync<string>(_kit.Db, "SELECT display_name FROM contacts.contacts WHERE id = $1", id));
    }

    [Theory]
    [InlineData("status = 'removed'", HttpStatusCode.NotFound)]
    [InlineData("role = 'viewer'", HttpStatusCode.Forbidden)]
    public async Task RACE_02_a_revocation_or_downgrade_committed_first_denies_the_waiting_mutation(string change, HttpStatusCode expected)
    {
        var member = await _kit.MemberAsync("member");
        await using var gate = await GateAsync($"UPDATE workspace.memberships SET {change} WHERE workspace_id = $1 AND user_id = $2",
            _kit.WorkspaceId, member.UserId);
        var before = await _kit.EffectsAsync();
        var create = _kit.CreateAsync(member.Browser, Body(email: "race@example.test"));
        await WaitBlockedByAsync(await BlockedAppPidAsync(), await gate.PidAsync()); // past the authorizer, waiting in the guard
        await gate.CommitAsync();
        using var response = await create;
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(before, await _kit.EffectsAsync()); // nothing written, the key released
    }

    [Fact]
    public async Task RACE_03_the_membership_guard_and_the_contact_write_share_one_connection_and_transaction()
    {
        var (id, etag) = await _kit.ContactAsync();
        _commands.Clear();
        using (var response = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["locale"] = "en" }, etag))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var guard = Assert.Single(_commands, static c => c.Context == nameof(WorkspacesDbContext) && c.Sql.Contains("FOR SHARE", StringComparison.Ordinal));
        var write = Assert.Single(_commands, static c => c.Context == nameof(ContactsDbContext) && c.Sql.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal));
        Assert.NotEqual(0, guard.Transaction);
        Assert.Equal((guard.Connection, guard.Transaction), (write.Connection, write.Transaction));
    }

    // ---------- IDEM-03, IDEM-09, AUD-02 (idempotency and atomicity boundaries) ----------

    [Fact]
    public async Task IDEM_03_a_same_key_request_while_the_first_is_running_is_409_in_progress_then_a_replay()
    {
        var (id, etag) = await _kit.ContactAsync();
        var key = NewKey();
        await using var gate = await GateAsync(LockContact, id);
        var first = _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, key);
        await BlockedAppPidAsync(); // holding its uncommitted reservation, waiting at RS-39
        using (var second = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, key))
        {
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode); // after the reservation lock_timeout (ADR-014 A3)
            Assert.Equal("OPERATION_IN_PROGRESS", await CodeAsync(second));
        }

        await gate.RollbackAsync();
        using (var archived = await first)
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        }

        using var replay = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(["contact.created", "contact.archived"], await _kit.AuditActionsAsync(id));
    }

    [Fact]
    public async Task IDEM_09_a_commit_the_server_rejects_persists_nothing_and_a_same_key_retry_runs_once()
    {
        await Admin.ExecAsync(_kit.Db, """
            CREATE FUNCTION contacts.test_reject_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic commit rejection'; END $$;
            CREATE CONSTRAINT TRIGGER test_reject_commit AFTER INSERT ON contacts.contacts DEFERRABLE INITIALLY DEFERRED
              FOR EACH ROW EXECUTE FUNCTION contacts.test_reject_commit();
            """);
        var key = NewKey();
        var before = await _kit.EffectsAsync();
        using (var rejected = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "commit@example.test"), key))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
        }

        Assert.Equal(before, await _kit.EffectsAsync()); // no contact, receipt or audit intent
        await Admin.ExecAsync(_kit.Db, "DROP TRIGGER test_reject_commit ON contacts.contacts; DROP FUNCTION contacts.test_reject_commit()");
        using (var retried = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "commit@example.test"), key))
        {
            Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        }

        Assert.Equal((before.Contacts + 1, before.Audits + 1, before.Keys + 1), await _kit.EffectsAsync());
    }

    [Fact]
    public async Task AUD_02_a_failing_audit_intent_rolls_back_the_contact_and_the_receipt()
    {
        await Admin.ExecAsync(_kit.Db, """
            CREATE FUNCTION messaging.test_fail_contact_audit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.payload->>'action' LIKE 'contact.%' THEN RAISE EXCEPTION 'synthetic outbox failure'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER test_fail_contact_audit BEFORE INSERT ON messaging.outbox_messages FOR EACH ROW EXECUTE FUNCTION messaging.test_fail_contact_audit();
            """);
        var before = await _kit.EffectsAsync();
        using (var failed = await _kit.CreateAsync(_kit.Owner.Browser, Body(email: "audit@example.test")))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        Assert.Equal(before, await _kit.EffectsAsync());
        await Admin.ExecAsync(_kit.Db, "DROP TRIGGER test_fail_contact_audit ON messaging.outbox_messages; DROP FUNCTION messaging.test_fail_contact_audit()");
    }

    // ---------- CONC-08, CONC-09 (cancellation, statement limit) ----------

    [Fact]
    public async Task CONC_08_a_request_cancelled_while_waiting_leaves_no_lock_transaction_or_change_behind()
    {
        var (id, etag) = await _kit.ContactAsync();
        await using var gate = await GateAsync(LockContact, id);
        using var abort = new CancellationTokenSource();
        var request = _kit.Owner.Browser.SendAsync(HttpMethod.Patch, $"{_kit.Path()}/{id:D}", new Dictionary<string, object?> { ["displayName"] = "Cancelled" },
            headers: new Dictionary<string, string> { ["If-Match"] = etag }, cancellation: abort.Token);
        await BlockedAppPidAsync();
        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await gate.RollbackAsync();

        for (var attempt = 0; attempt < 200 && await StuckAsync() > 0; attempt++)
        {
            await Task.Delay(25, Ct);
        }

        Assert.Equal(0L, await StuckAsync());
        using var next = await _kit.PatchAsync(_kit.Owner.Browser, id, new Dictionary<string, object?> { ["displayName"] = "After" }, etag);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode); // the cancelled request changed nothing
        Assert.Equal(2L, await _kit.VersionAsync(id));

        Task<long> StuckAsync() => Admin.ScalarAsync<long>(_kit.Db, """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND usename = 'docrelay_app' AND (state LIKE 'idle in transaction%' OR wait_event_type = 'Lock')
            """);
    }

    [Fact]
    public async Task CONC_09_a_lock_wait_past_the_statement_limit_is_500_and_persists_nothing()
    {
        var (id, etag) = await _kit.ContactAsync();
        await using var gate = await GateAsync(LockContact, id);
        var clock = Stopwatch.StartNew();
        using (var response = await _kit.ArchiveAsync(_kit.Owner.Browser, id, etag))
        {
            clock.Stop();
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("INTERNAL_ERROR", await CodeAsync(response));
        }

        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(14), $"{clock.Elapsed.TotalSeconds:F1} s"); // the pinned 15 s statement limit
        await gate.RollbackAsync();
        Assert.Equal(1L, await _kit.VersionAsync(id));
        Assert.Equal(["contact.created"], await _kit.AuditActionsAsync(id));
        Assert.Equal(1L, (await _kit.EffectsAsync()).Keys); // only the create's receipt
    }

    // ---------- CONC-10 (separate hosts) ----------

    [Fact]
    public async Task CONC_10_parallel_creates_and_updates_across_two_hosts_have_exactly_one_effect()
    {
        var replica = await _kit.Workspaces.StartAsync(generateKeys: false, durableIdempotency: true); // a replica on the same key ring
        var browsers = new[] { _kit.Owner.Browser, _kit.Owner.Browser.On(replica) };
        var creates = Enumerable.Range(0, 10).Select(i => _kit.CreateAsync(browsers[i % 2], Body(email: "parallel@example.test"))).ToList();
        var created = await Task.WhenAll(creates);
        Assert.Single(created, static r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(created.Where(static r => r.StatusCode != HttpStatusCode.Created), static r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        var id = (await JsonAsync(created.Single(static r => r.StatusCode == HttpStatusCode.Created))).GetProperty("id").GetGuid();
        var etag = ETag(created.Single(static r => r.StatusCode == HttpStatusCode.Created));
        Array.ForEach(created, static r => r.Dispose());

        var updates = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            _kit.PatchAsync(browsers[i % 2], id, new Dictionary<string, object?> { ["displayName"] = $"Parallel {i}" }, etag)));
        Assert.Single(updates, static r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(updates.Where(static r => r.StatusCode != HttpStatusCode.OK), static r => Assert.Equal((HttpStatusCode)412, r.StatusCode));
        Array.ForEach(updates, static r => r.Dispose());
        Assert.Equal(2L, await _kit.VersionAsync(id));
        Assert.Equal(["contact.created", "contact.updated"], await _kit.AuditActionsAsync(id));
    }

    // ---------- DUP-06, store level (I-5, architect m-1) ----------

    [Fact]
    public async Task DUP_06_a_unique_violation_on_another_constraint_propagates_and_is_never_a_duplicate_contact()
    {
        var (id, _) = await _kit.ContactAsync(email: "pk@example.test");
        await using var scope = _kit.Host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(_kit.WorkspaceId); // test setup only (authorization not under test)
        var store = scope.ServiceProvider.GetRequiredService<IContactStore>();
        var clash = Contact.Create(id, _kit.WorkspaceId, ContactRules.Person, "Same Id", new EmailAddress("pk-other@example.test", "pk-other@example.test"),
            "en", null, DateTimeOffset.UtcNow);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => store.InsertAsync(clash, Ct));
        Assert.Contains(Chain(error).OfType<PostgresException>(), static p => p is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "pk_contacts" });
    }

    private static IEnumerable<Exception> Chain(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }

    /// <summary>Records every command of the two contexts with its connection and transaction identity (RACE-03).</summary>
    private sealed class ContextCommands : DbCommandInterceptor, IEnumerable<ContextCommands.Entry>
    {
        private readonly ConcurrentQueue<Entry> _entries = new();

        public sealed record Entry(string Context, string Sql, int Connection, int Transaction);

        public void Clear() => _entries.Clear();

        public IEnumerator<Entry> GetEnumerator() => _entries.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private void Add(DbCommand command, CommandEventData data) => _entries.Enqueue(new Entry(
            data.Context?.GetType().Name ?? "", command.CommandText, RuntimeHelpers.GetHashCode(command.Connection!),
            command.Transaction is null ? 0 : RuntimeHelpers.GetHashCode(command.Transaction)));

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Add(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Add(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Add(command, eventData);
            return ValueTask.FromResult(result);
        }
    }
}
