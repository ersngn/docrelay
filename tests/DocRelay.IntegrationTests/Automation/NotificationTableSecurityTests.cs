using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Workspaces;
using Npgsql;
using static DocRelay.IntegrationTests.Database.GeneratedSql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>
/// The two tables as an attacker with a role's credentials meets them (N01 design §4.3, INV-1, INV-4, INV-7; matrix T8, T19, T23, S8, S9, S11): the database itself refuses a second
/// possible acceptance, a final row that keeps its secret, text in a code, another tenant's rows and every ungranted statement. The exact catalog is pinned by
/// <see cref="AutomationCatalogExpectation"/>.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class NotificationTableSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string InsertAttempt = """
        INSERT INTO automation.delivery_attempts (id, workspace_id, notification_id, attempt_no, provider, status, error_code, finished_at)
        VALUES ($1, $2, $3, $4, 'smtp', $5, nullif($6, ''), CASE WHEN $5 <> 'sending' THEN now() END)
        """;

    private IsolatedDatabase db = null!;
    private InvitationKit _k = null!;
    private QueuedInvitation _queued = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(NotificationTableSecurityTests));
        _k = await InvitationKit.CreateAsync(db);
        _queued = await _k.QueueAsync();
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    private Task<long> AsAppAsync(string sql, params object[] values) => RoleSql.ExecAsync(db.RuntimeConnectionString, sql, workspace: _k.Workspace, values: values);

    private Task<long> AttemptAsync(int number, string status, string code) => AsAppAsync(InsertAttempt, Guid.CreateVersion7(), _k.Workspace, _queued.Id, number, status, code);

    private async Task<string> RefusedAsync(string sql, params object[] values) => (await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(sql, values))).ConstraintName ?? "";

    /// <summary>T8, S8: beside an attempt that is open, accepted, bounced or uncertain there is no second one, whoever writes it.</summary>
    [Theory]
    [InlineData("sending", "")]
    [InlineData("sent", "")]
    [InlineData("bounced", "recipient_rejected")]
    [InlineData("failed", "outcome_unknown")]
    [InlineData("delivered", "")]
    public async Task T8_no_second_attempt_exists_beside_one_that_may_have_been_accepted(string status, string code)
    {
        await AttemptAsync(1, status, code);

        var error = await Assert.ThrowsAsync<PostgresException>(() => AttemptAsync(2, "sending", ""));

        Assert.Equal((PostgresErrorCodes.UniqueViolation, "uq_delivery_attempts_possible_acceptance"), (error.SqlState, error.ConstraintName));
    }

    [Fact]
    public async Task T8_after_a_definite_failure_the_next_attempt_is_possible_and_a_failure_without_a_code_is_not()
    {
        await AttemptAsync(1, "failed", "smtp_4xx");
        await AttemptAsync(2, "sending", "");

        Assert.Equal("ck_delivery_attempts_failed_code", (await Assert.ThrowsAsync<PostgresException>(() => AttemptAsync(3, "failed", ""))).ConstraintName);
        Assert.Equal("uq_automation_delivery_attempts_attempt", (await Assert.ThrowsAsync<PostgresException>(() => AttemptAsync(1, "failed", "smtp_4xx"))).ConstraintName);
        Assert.Equal("ck_delivery_attempts_attempt_no", (await Assert.ThrowsAsync<PostgresException>(() => AttemptAsync(21, "failed", "smtp_4xx"))).ConstraintName);
    }

    /// <summary>T20 at the database: no writer can end a notification and keep the secret, claim a sending without one, or store text as a reason.</summary>
    [Fact]
    public async Task T20_the_checks_hold_for_every_writer()
    {
        const string update = "UPDATE automation.notifications SET status = $2, last_error_code = nullif($3, ''), protected_payload = CASE WHEN $4 THEN protected_payload END WHERE id = $1";

        Assert.Equal("ck_notifications_payload_erased", await RefusedAsync(update, _queued.Id, "failed", "expired", true));
        Assert.Equal("ck_notifications_payload_erased", await RefusedAsync(update, _queued.Id, "sending", "", false));
        Assert.Equal("ck_notifications_reason", await RefusedAsync(update, _queued.Id, "failed", "", false));
        Assert.Equal("ck_notifications_reason", await RefusedAsync(update, _queued.Id, "bounced", "", false));
        Assert.Equal("ck_notifications_sent", await RefusedAsync(update, _queued.Id, "sent", "", false)); // no time
        Assert.Equal("ck_notifications_status", await RefusedAsync(update, _queued.Id, "unknown", "x", false));
        foreach (var text in new[] { "550 5.1.1 no such user", "sentinel.person@example.test", "Expired", new string('a', 81), "expired\n" })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => AsAppAsync(update, _queued.Id, "failed", text, false));
            Assert.True(refused.ConstraintName == "ck_notifications_last_error_code" || refused.SqlState == PostgresErrorCodes.StringDataRightTruncation, text);
        }

        Assert.Equal(1, await AsAppAsync(update, _queued.Id, "failed", "expired", false)); // the control
        Assert.Equal("ck_delivery_attempts_error_code", (await Assert.ThrowsAsync<PostgresException>(() => AttemptAsync(1, "failed", "550 rejected"))).ConstraintName);
    }

    /// <summary>T19, S11: what the runtime role may not do, and that no other role reaches either table.</summary>
    [Fact]
    public async Task T19_only_the_runtime_role_reaches_the_tables_and_only_as_granted()
    {
        foreach (var statement in new[]
                 {
                     "UPDATE automation.notifications SET delivery_address = 'x@example.test'", "UPDATE automation.notifications SET dedup_key = 'x'", "UPDATE automation.notifications SET payload_expires_at = now()",
                     "UPDATE automation.notifications SET workspace_id = gen_random_uuid()", "DELETE FROM automation.notifications", "TRUNCATE automation.notifications CASCADE",
                     "INSERT INTO automation.notifications (id, sent_at) VALUES (gen_random_uuid(), now())", "INSERT INTO automation.notifications (id, created_at) VALUES (gen_random_uuid(), now())",
                     "UPDATE automation.delivery_attempts SET attempt_no = 2", "UPDATE automation.delivery_attempts SET notification_id = gen_random_uuid()", "DELETE FROM automation.delivery_attempts",
                     "INSERT INTO automation.delivery_attempts (id, created_at) VALUES (gen_random_uuid(), now())", "CREATE TABLE automation.x (id int)",
                 })
        {
            await RoleSql.AssertDeniedAsync(db.RuntimeConnectionString, statement, workspace: _k.Workspace);
        }

        foreach (var login in new[] { db.SchedulerConnectionString, db.ControlConnectionString, db.MailerConnectionString })
        {
            foreach (var table in new[] { "automation.notifications", "automation.delivery_attempts" })
            {
                await RoleSql.AssertDeniedAsync(login, $"SELECT count(*) FROM {table}", workspace: _k.Workspace);
            }
        }
    }

    /// <summary>T23, S9, INV-7: another workspace, and no workspace, see nothing, change nothing and cannot attach a row to this one.</summary>
    [Fact]
    public async Task T23_another_scope_neither_sees_nor_changes_nor_adds_to_a_notification()
    {
        await AttemptAsync(1, "failed", "smtp_4xx");
        var stranger = Guid.CreateVersion7();
        await _k.H.SeedWorkspaceAsync(stranger);
        foreach (var scope in new Guid?[] { stranger, null })
        {
            foreach (var table in new[] { "automation.notifications", "automation.delivery_attempts" })
            {
                Assert.Equal(0L, await RoleSql.ScalarAsync(db.RuntimeConnectionString, $"SELECT count(*) FROM {table}", workspace: scope));
            }

            Assert.Equal(0, await RoleSql.ExecAsync(db.RuntimeConnectionString,
                "UPDATE automation.notifications SET status = 'failed', last_error_code = 'expired', protected_payload = NULL WHERE id = $1", workspace: scope, values: _queued.Id));
        }

        Assert.Equal(2L, await RoleSql.ScalarAsync(db.RuntimeConnectionString,
            "SELECT (SELECT count(*) FROM automation.notifications) + (SELECT count(*) FROM automation.delivery_attempts)", workspace: _k.Workspace)); // the control
        var foreign = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.ExecAsync(db.RuntimeConnectionString, InsertAttempt, workspace: stranger,
            values: [Guid.CreateVersion7(), _k.Workspace, _queued.Id, 2, "sending", ""]));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, foreign.SqlState); // RLS WITH CHECK
        var dangling = await Assert.ThrowsAsync<PostgresException>(() => RoleSql.ExecAsync(db.RuntimeConnectionString, InsertAttempt, workspace: stranger,
            values: [Guid.CreateVersion7(), stranger, _queued.Id, 2, "sending", ""]));
        Assert.Equal("fk_automation_delivery_attempts_notification_id", dangling.ConstraintName); // the composite key
    }

    /// <summary>The Worker's writes (standards §7), as the real role: a marker of the granted columns, updates of the delivery state only, each by id and expected state.</summary>
    [Fact]
    public async Task The_workers_statements_write_only_the_delivery_state()
    {
        _k.Commands.Clear();
        await _k.RunEmailAsync();

        var statements = Statements(_k.Commands.Commands).ToList();
        Assert.Equal(["attempt_no", "error_code", "finished_at", "id", "notification_id", "provider", "provider_message_id", "status", "workspace_id"],
            Sorted(InsertColumns(Single(_k.Commands.Commands, "INSERT INTO automation.delivery_attempts"))));
        Assert.Equal(["error_code", "finished_at", "status"], Sorted(SetColumns(Single(_k.Commands.Commands, "UPDATE automation.delivery_attempts"))));
        var updates = statements.Where(static s => s.StartsWith("UPDATE automation.notifications", StringComparison.Ordinal)).ToList();
        Assert.Equal([["status"], ["last_error_code", "protected_payload", "sent_at", "status"]], updates.Select(static u => Sorted(SetColumns(u))));
        Assert.All(updates, static u => Assert.Matches(@"WHERE n\.workspace_id = @\w+ AND n\.id = @\w+ AND n\.status", u));
        Assert.DoesNotContain(statements, static s => s.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase));

        // Lock order (§4.5): in every command the notification is locked before its attempts are read.
        var locks = statements.Select(static (s, i) => (s, i)).Where(static x => x.s.Contains("FOR UPDATE", StringComparison.Ordinal)).Select(static x => x.i).ToList();
        var reads = statements.Select(static (s, i) => (s, i)).Where(static x => x.s.StartsWith("SELECT d.attempt_no", StringComparison.Ordinal)).Select(static x => x.i).ToList();
        Assert.Equal(2, locks.Count);
        Assert.Equal(locks.Select(static i => i + 1), reads);
    }
}
