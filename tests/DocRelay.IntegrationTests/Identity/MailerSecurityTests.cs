using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.Identity.Infrastructure.Outbound.Delivery;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// ADR-015 §10.20–26, §10.39 and §10.40 (I01-T04, Amendment A7): the mailer lease protocol on real PostgreSQL with the
/// real roles — rows are queued by <c>docrelay_control</c> through its user-scoped INSERT policy, and every mailer
/// statement runs as <c>docrelay_mailer</c> through <see cref="MailerDataSource"/> or a plain mailer connection (no
/// administrator connection with SET ROLE). "The lease passed" is established by polling the database clock. §10.27 and
/// the runtime half of §10.28 are <c>IdentityDatabaseSecurityTests</c>; the log half of §10.28 is in the relay tests.
/// </summary>
public sealed class MailerSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";
    private const string CheckViolation = "23514";
    private static readonly string[] Kinds = ["email_verification"];
    private IsolatedDatabase db = null!;
    private MailerDataSource _mailer = null!;
    private OutboundMessageQueue _queue = null!;
    private Guid _user;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(MailerSecurityTests));
        _mailer = MailerDataSource.Create(db.MailerConnectionString);
        _queue = new OutboundMessageQueue(_mailer);
        _user = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, security_stamp, concurrency_stamp,
                                        phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone)
            VALUES ($1, $2, upper($2), $2, upper($2), 's0', 'c0', false, false, true, 0, 'en', 'UTC')
            """, _user, $"mailer-{_user:N}@example.test");
    }

    public async ValueTask DisposeAsync()
    {
        await _mailer.DisposeAsync();
        await TestCleanup.DisposeAllAsync(db);
    }

    /// <summary>Queues a row as <c>docrelay_control</c> (its INSERT policy: own user, queued, no attempts).</summary>
    private async Task<Guid> QueueAsync(string expiresIn = "1 day", int maxAttempts = 8, string availableIn = "0 seconds",
        string kind = "email_verification", string recipient = "x@example.test")
    {
        var id = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(db.ControlConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.user_id', $1, true)", connection, transaction))
        {
            scope.Parameters.Add(new NpgsqlParameter { Value = _user.ToString() });
            await scope.ExecuteNonQueryAsync(Ct);
        }

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO identity.outbound_messages (id, user_id, kind, recipient_email, locale, payload, key_version, status, attempt_count,
                                                    max_attempts, available_at, expires_at)
            VALUES ($1, $2, $3, $4, 'en', '\x00'::bytea, 2, 'queued', 0, $5, now() + $6::interval, now() + $7::interval)
            """, connection, transaction))
        {
            foreach (var value in new object[] { id, _user, kind, recipient, maxAttempts, availableIn, expiresIn })
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            await insert.ExecuteNonQueryAsync(Ct);
        }

        await transaction.CommitAsync(Ct);
        return id;
    }

    private Task<ClaimedOutboundMessage?> ClaimAsync(TimeSpan? lease = null) => _queue.ClaimAsync(Kinds, lease ?? TimeSpan.FromMinutes(3), Ct);

    /// <summary>Waits (bounded) until the database clock has passed the row's lease.</summary>
    private async Task WaitForLeaseToPassAsync(Guid id)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await Admin.ScalarAsync<bool>(db, "SELECT now() > lease_until FROM identity.outbound_messages WHERE id = $1", id))
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Fail("The lease did not pass in time.");
    }

    private async Task<T> AsMailerAsync<T>(string sql, params object[] values)
    {
        await using var connection = await _mailer.OpenConnectionAsync(Ct);
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            ? (T)Convert.ChangeType((await command.ExecuteScalarAsync(Ct))!, typeof(T), System.Globalization.CultureInfo.InvariantCulture)
            : (T)(object)await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task OpenAndCloseAsync(MailerDataSource source)
    {
        await using var connection = await source.OpenConnectionAsync(Ct);
    }

    private Task<long> VisibleAsync(Guid id) => AsMailerAsync<long>("SELECT count(*) FROM identity.outbound_messages WHERE id = $1", id);

    private Task<string> StatusAsync(Guid id) => Admin.ScalarAsync<string>(db, "SELECT status FROM identity.outbound_messages WHERE id = $1", id);

    [Fact]
    public async Task S10_20_two_concurrent_claims_get_different_rows_each_with_its_own_lease_and_attempt()
    {
        var first = await QueueAsync();
        var second = await QueueAsync();

        // Connection A claims inside an open transaction and keeps the row lock; B claims meanwhile.
        await using var a = await _mailer.OpenConnectionAsync(Ct);
        await using var transaction = await a.BeginTransactionAsync(Ct);
        Guid claimedByA, tokenA;
        await using (var claim = new NpgsqlCommand(OutboundMessageQueue.ClaimSql, a, transaction))
        {
            claim.Parameters.Add(new NpgsqlParameter { Value = Kinds });
            claim.Parameters.Add(new NpgsqlParameter { Value = TimeSpan.FromMinutes(3) });
            await using var reader = await claim.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            (claimedByA, tokenA) = (reader.GetGuid(0), reader.GetGuid(7));
        }

        var b = await ClaimAsync();
        await transaction.CommitAsync(Ct);

        Assert.Equal(first, claimedByA);
        Assert.Equal(second, b!.Id);
        Assert.NotEqual(tokenA, b.LeaseToken);
        Assert.Equal(1, b.AttemptCount);
        Assert.Equal(["sending", "sending"], new[] { await StatusAsync(first), await StatusAsync(second) });
        Assert.Equal(1, await Admin.ScalarAsync<int>(db, "SELECT attempt_count FROM identity.outbound_messages WHERE id = $1", first));
    }

    /// <summary>
    /// §10.21 as amended by A7: completion is fenced, and a completed row is final for the mailer — it cannot be claimed,
    /// completed, retried, dead-lettered or updated again. It stays readable by the mailer until it expires (the
    /// approved terminal-row visibility, <c>outbound_mailer_terminal_select</c>), never afterwards.
    /// </summary>
    [Fact]
    public async Task S10_21_completion_is_fenced_and_a_completed_row_is_final()
    {
        await QueueAsync();
        var claimed = (await ClaimAsync())!;

        Assert.False(await _queue.CompleteAsync(claimed with { LeaseToken = Guid.NewGuid() }, Ct)); // stale token
        Assert.Equal("sending", await StatusAsync(claimed.Id));
        Assert.True(await _queue.CompleteAsync(claimed, Ct));
        Assert.Equal("sent", await StatusAsync(claimed.Id));
        Assert.Equal(1, await Admin.ScalarAsync<int>(db,
            "SELECT count(*)::int FROM identity.outbound_messages WHERE id = $1 AND sent_at IS NOT NULL AND lease_token IS NULL AND lease_until IS NULL", claimed.Id));

        await AssertTerminalRowIsFinalAsync(claimed, "sent");
    }

    /// <summary>
    /// What every terminal row guarantees (A7): no claim, no second finish, no direct UPDATE (zero rows: it is outside
    /// <c>outbound_mailer_update</c>'s USING), unchanged by any attempt, visible to the mailer only while unexpired.
    /// </summary>
    private async Task AssertTerminalRowIsFinalAsync(ClaimedOutboundMessage message, string status)
    {
        var before = await Admin.ScalarAsync<string>(db, "SELECT row_to_json(o)::text FROM identity.outbound_messages o WHERE id = $1", message.Id);

        Assert.Null(await ClaimAsync());
        Assert.False(await _queue.CompleteAsync(message, Ct));
        Assert.False(await _queue.RetryAsync(message, TimeSpan.Zero, "smtp_4xx", Ct));
        Assert.False(await _queue.DeadLetterAsync(message, "smtp_4xx", Ct));
        foreach (var update in new[]
        {
            "UPDATE identity.outbound_messages SET status = 'queued', available_at = now() WHERE id = $1",
            "UPDATE identity.outbound_messages SET status = 'sending', lease_token = gen_random_uuid(), lease_until = now() + interval '1 minute' WHERE id = $1",
            "UPDATE identity.outbound_messages SET status = 'sent', sent_at = now() WHERE id = $1",
            "UPDATE identity.outbound_messages SET last_error_code = 'x', attempt_count = 0 WHERE id = $1",
            "UPDATE identity.outbound_messages SET last_error_code = 'x' WHERE status IN ('sent', 'dead') AND $1::uuid IS NOT NULL",
        })
        {
            Assert.Equal(0, await AsMailerAsync<int>(update, message.Id));
        }

        var error = await Assert.ThrowsAsync<PostgresException>(() => AsMailerAsync<int>(
            "UPDATE identity.outbound_messages SET payload = '\\x01'::bytea WHERE id = $1", message.Id));
        Assert.Equal(PermissionDenied, error.SqlState);

        Assert.Equal(status, await StatusAsync(message.Id));
        Assert.Equal(before, await Admin.ScalarAsync<string>(db, "SELECT row_to_json(o)::text FROM identity.outbound_messages o WHERE id = $1", message.Id));
        Assert.Equal(1L, await VisibleAsync(message.Id)); // the approved visibility until expiry
    }

    [Fact]
    public async Task S10_22_an_expired_lease_is_reclaimed_with_a_new_token_and_the_first_worker_is_fenced_out()
    {
        await QueueAsync();
        var first = (await ClaimAsync(TimeSpan.FromSeconds(1)))!;
        await WaitForLeaseToPassAsync(first.Id);

        var second = (await ClaimAsync())!;

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.LeaseToken, second.LeaseToken);
        Assert.Equal(2, second.AttemptCount);
        Assert.False(await _queue.CompleteAsync(first, Ct));
        Assert.True(await _queue.CompleteAsync(second, Ct));
    }

    [Fact]
    public async Task S10_23_an_expired_row_cannot_be_claimed_selected_or_updated_and_one_expiring_while_sending_cannot_complete()
    {
        var expired = await QueueAsync(expiresIn: "-1 second");

        Assert.Null(await ClaimAsync());
        Assert.Equal(0L, await VisibleAsync(expired));
        Assert.Equal(0, await AsMailerAsync<int>("UPDATE identity.outbound_messages SET last_error_code = 'x' WHERE id = $1", expired));

        var expiring = await QueueAsync(expiresIn: "2 seconds");
        var claimed = (await ClaimAsync())!;
        Assert.Equal(expiring, claimed.Id);
        for (var attempt = 0; attempt < 100 && await VisibleAsync(expiring) > 0; attempt++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.False(await _queue.CompleteAsync(claimed, Ct));
        Assert.Equal("sending", await StatusAsync(expiring));
    }

    [Fact]
    public async Task S10_24_retry_and_dead_letter_are_fenced_and_the_last_attempt_cannot_be_retried()
    {
        await QueueAsync();
        var claimed = (await ClaimAsync())!;
        var before = await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT available_at FROM identity.outbound_messages WHERE id = $1", claimed.Id);

        Assert.False(await _queue.RetryAsync(claimed with { LeaseToken = Guid.NewGuid() }, TimeSpan.FromMinutes(1), "smtp_4xx", Ct));
        Assert.False(await _queue.DeadLetterAsync(claimed with { LeaseToken = Guid.NewGuid() }, "smtp_4xx", Ct));
        Assert.True(await _queue.RetryAsync(claimed, TimeSpan.FromMinutes(1), "smtp_4xx", Ct));
        Assert.Equal("queued", await StatusAsync(claimed.Id));
        Assert.True(await Admin.ScalarAsync<DateTimeOffset>(db, "SELECT available_at FROM identity.outbound_messages WHERE id = $1", claimed.Id) > before);

        // The last attempt: the retry statement affects no row, the fenced dead letter does.
        await QueueAsync(maxAttempts: 1);
        var last = (await ClaimAsync())!;
        Assert.Equal(1, last.MaxAttempts);
        Assert.False(await _queue.RetryAsync(last, TimeSpan.FromMinutes(1), "smtp_4xx", Ct));
        Assert.True(await _queue.DeadLetterAsync(last, "smtp_4xx", Ct));
        Assert.Equal("dead", await StatusAsync(last.Id));
        Assert.Equal("smtp_4xx", await Admin.ScalarAsync<string>(db, "SELECT last_error_code FROM identity.outbound_messages WHERE id = $1", last.Id));
        await AssertTerminalRowIsFinalAsync(last, "dead");

        // The CHECK rejects a queued row without an attempt left, whoever writes it.
        await QueueAsync(maxAttempts: 1);
        var capped = (await ClaimAsync())!;
        var error = await Assert.ThrowsAsync<PostgresException>(() => AsMailerAsync<int>(
            "UPDATE identity.outbound_messages SET status = 'queued', lease_token = NULL, lease_until = NULL WHERE id = $1", capped.Id));
        Assert.Equal(CheckViolation, error.SqlState);

        Assert.Equal("sending", await StatusAsync(capped.Id));
    }

    [Fact]
    public async Task S10_24_a_dead_letter_with_an_attempt_left_is_fenced_and_final()
    {
        await QueueAsync();
        var claimed = (await ClaimAsync())!;

        Assert.False(await _queue.DeadLetterAsync(claimed with { LeaseToken = Guid.NewGuid() }, "payload_invalid", Ct));
        Assert.Equal("sending", await StatusAsync(claimed.Id));
        Assert.True(await _queue.DeadLetterAsync(claimed, "payload_invalid", Ct));
        Assert.Equal("dead", await StatusAsync(claimed.Id));
        await AssertTerminalRowIsFinalAsync(claimed, "dead");
    }

    [Fact]
    public async Task Expired_terminal_rows_are_invisible_and_unchangeable_for_the_mailer()
    {
        await QueueAsync(expiresIn: "3 seconds");
        var sent = (await ClaimAsync())!;
        Assert.True(await _queue.CompleteAsync(sent, Ct));
        await QueueAsync(expiresIn: "3 seconds");
        var dead = (await ClaimAsync())!;
        Assert.True(await _queue.DeadLetterAsync(dead, "payload_invalid", Ct));
        Assert.Equal(1L, await VisibleAsync(sent.Id));
        Assert.Equal(1L, await VisibleAsync(dead.Id));

        for (var attempt = 0; attempt < 200 && !await Admin.ScalarAsync<bool>(db,
                 "SELECT bool_and(expires_at < now()) FROM identity.outbound_messages WHERE id = ANY($1)", new[] { sent.Id, dead.Id }); attempt++)
        {
            await Task.Delay(50, Ct);
        }

        foreach (var row in new[] { sent, dead })
        {
            Assert.Equal(0L, await VisibleAsync(row.Id));
            Assert.Equal(0L, await AsMailerAsync<long>("SELECT count(payload) FROM identity.outbound_messages WHERE id = $1", row.Id));
            Assert.Equal(0, await AsMailerAsync<int>("UPDATE identity.outbound_messages SET status = 'queued' WHERE id = $1", row.Id));
        }

        Assert.Equal(0L, await AsMailerAsync<long>("SELECT count(*) FROM identity.outbound_messages"));
    }

    /// <summary>
    /// The negative control for A7: with the terminal-row SELECT policy removed (the merged I01-T01 policy set), the
    /// fenced finishes to <c>sent</c> and <c>dead</c> and the sweep fail with 42501, while the retry to <c>queued</c>
    /// still works — PostgreSQL checks the new row of an UPDATE that reads the table against the role's SELECT policies.
    /// </summary>
    [Fact]
    public async Task Negative_control_without_the_terminal_select_policy_every_terminal_finish_fails_with_42501()
    {
        await Admin.ExecAsync(db, "DROP POLICY outbound_mailer_terminal_select ON identity.outbound_messages");

        await QueueAsync();
        var toSend = (await ClaimAsync())!;
        await QueueAsync();
        var toKill = (await ClaimAsync())!;
        await QueueAsync();
        var toRetry = (await ClaimAsync())!;
        await QueueAsync(maxAttempts: 1);
        var exhausted = (await ClaimAsync(TimeSpan.FromSeconds(1)))!;
        await WaitForLeaseToPassAsync(exhausted.Id);

        foreach (var finish in new Func<Task>[]
        {
            () => _queue.CompleteAsync(toSend, Ct),
            () => _queue.DeadLetterAsync(toKill, "payload_invalid", Ct),
            () => _queue.SweepExhaustedAsync(10, Ct),
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(finish);
            Assert.Equal(PermissionDenied, error.SqlState);
            // The RLS new-row check, not a missing grant (which would also be 42501). PostgreSQL leaves TableName unset here.
            Assert.Equal("new row violates row-level security policy for table \"outbound_messages\"", error.MessageText);
        }

        Assert.True(await _queue.RetryAsync(toRetry, TimeSpan.Zero, "smtp_4xx", Ct));
        Assert.Equal(["sending", "sending", "sending"], new[] { await StatusAsync(toSend.Id), await StatusAsync(toKill.Id), await StatusAsync(exhausted.Id) });
    }

    [Theory]
    [InlineData("UPDATE identity.outbound_messages SET payload = '\\x01'::bytea")]
    [InlineData("UPDATE identity.outbound_messages SET recipient_email = 'other@example.test'")]
    [InlineData("UPDATE identity.outbound_messages SET user_id = gen_random_uuid()")]
    [InlineData("UPDATE identity.outbound_messages SET kind = 'password_reset'")]
    [InlineData("UPDATE identity.outbound_messages SET expires_at = now() + interval '1 year'")]
    [InlineData("DELETE FROM identity.outbound_messages")]
    [InlineData("INSERT INTO identity.outbound_messages (id) VALUES (gen_random_uuid())")]
    [InlineData("SELECT count(user_id) FROM identity.outbound_messages")]
    [InlineData("SELECT count(created_at) FROM identity.outbound_messages")]
    [InlineData("SELECT count(sent_at) FROM identity.outbound_messages")]
    [InlineData("SELECT count(last_error_code) FROM identity.outbound_messages")]
    [InlineData("SELECT count(*) FROM identity.users")]
    [InlineData("SELECT count(*) FROM identity.user_tokens")]
    [InlineData("SELECT count(*) FROM identity.consent_records")]
    [InlineData("SELECT count(*) FROM identity.request_quotas")]
    public async Task S10_25_the_mailer_is_denied_every_other_column_and_command(string sql)
    {
        await QueueAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => AsMailerAsync<long>(sql));
        Assert.Equal(PermissionDenied, error.SqlState);
    }

    [Fact]
    public async Task S10_25_the_mailer_reaches_no_workspace_tenant_or_queue_table()
    {
        var tables = await Admin.ColumnAsync<string>(db, """
            SELECT format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'r' AND n.nspname NOT IN ('identity', 'pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_%'
            ORDER BY 1
            """);
        Assert.NotEmpty(tables);

        foreach (var table in tables)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => AsMailerAsync<long>($"SELECT count(*) FROM {table}"));
            Assert.Equal(PermissionDenied, error.SqlState);
        }
    }

    [Fact]
    public async Task S10_26_user_and_workspace_settings_change_nothing_the_mailer_sees_and_preset_settings_are_refused()
    {
        await QueueAsync();
        var plain = await AsMailerAsync<long>("SELECT count(*) FROM identity.outbound_messages");

        await using (var connection = await _mailer.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using var set = new NpgsqlCommand(
                "SELECT set_config('app.user_id', $1, true), set_config('app.workspace_id', $2, true)", connection, transaction);
            set.Parameters.Add(new NpgsqlParameter { Value = _user.ToString() });
            set.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7().ToString() });
            await set.ExecuteNonQueryAsync(Ct);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM identity.outbound_messages", connection, transaction);
            Assert.Equal(plain, (long)(await count.ExecuteScalarAsync(Ct))!);
        }

        var preset = new NpgsqlConnectionStringBuilder(db.MailerConnectionString) { Options = $"-c app.user_id={_user}" }.ConnectionString;
        await using var refusing = MailerDataSource.Create(preset);
        await Assert.ThrowsAnyAsync<Exception>(() => OpenAndCloseAsync(refusing));
    }

    [Fact]
    public async Task S10_26_only_the_mailer_role_is_accepted_by_its_data_source()
    {
        foreach (var other in new[] { db.ControlConnectionString, db.RuntimeConnectionString, db.SchedulerConnectionString })
        {
            await using var wrong = MailerDataSource.Create(other);
            await Assert.ThrowsAnyAsync<Exception>(() => OpenAndCloseAsync(wrong));
        }
    }

    [Fact]
    public async Task S10_39_fifty_exhausted_rows_ahead_never_take_the_claim_slot()
    {
        var exhausted = new List<Guid>();
        for (var i = 0; i < 50; i++)
        {
            exhausted.Add(await QueueAsync(maxAttempts: 1));
        }

        for (var i = 0; i < 50; i++)
        {
            Assert.NotNull(await ClaimAsync(TimeSpan.FromSeconds(1))); // each row's only attempt
        }

        await WaitForLeaseToPassAsync(exhausted[^1]);
        var eligible = await QueueAsync(); // queued after them, so ordered behind every exhausted row

        var claimed = await ClaimAsync();
        Assert.Equal(eligible, claimed!.Id);
        Assert.Null(await ClaimAsync()); // no exhausted row is ever returned
    }

    [Fact]
    public async Task S10_40_the_sweep_is_bounded_skips_locked_rows_and_leaves_live_leases_and_remaining_attempts_alone()
    {
        const int Batch = 4;
        var exhausted = new List<ClaimedOutboundMessage>();
        for (var i = 0; i < (2 * Batch) + 1; i++)
        {
            await QueueAsync(maxAttempts: 1);
            exhausted.Add((await ClaimAsync(TimeSpan.FromSeconds(1)))!);
        }

        await QueueAsync(maxAttempts: 1);
        var live = (await ClaimAsync(TimeSpan.FromMinutes(10)))!; // exhausted, but its lease is live
        await QueueAsync(maxAttempts: 3);
        var withAttemptsLeft = (await ClaimAsync(TimeSpan.FromSeconds(1)))!;
        foreach (var row in exhausted.Append(withAttemptsLeft))
        {
            await WaitForLeaseToPassAsync(row.Id);
        }

        // A concurrent claim holds one exhausted row's lock: the sweep skips it.
        await using var holder = await _mailer.OpenConnectionAsync(Ct);
        await using var transaction = await holder.BeginTransactionAsync(Ct);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM identity.outbound_messages WHERE id = $1 FOR UPDATE", holder, transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = exhausted[0].Id });
            await lockRow.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal(Batch, await _queue.SweepExhaustedAsync(Batch, Ct));
        Assert.Equal(Batch, await _queue.SweepExhaustedAsync(Batch, Ct));
        Assert.Equal(0, await _queue.SweepExhaustedAsync(Batch, Ct)); // only the locked one is left
        await transaction.RollbackAsync(Ct);
        Assert.Equal(1, await _queue.SweepExhaustedAsync(Batch, Ct));

        Assert.All(exhausted, row => Assert.Equal("dead", StatusAsync(row.Id).GetAwaiter().GetResult()));
        Assert.Equal("attempts_exhausted", await Admin.ScalarAsync<string>(db, "SELECT last_error_code FROM identity.outbound_messages WHERE id = $1", exhausted[1].Id));
        Assert.Equal("sending", await StatusAsync(live.Id));
        Assert.Equal("sending", await StatusAsync(withAttemptsLeft.Id));
        Assert.False(await _queue.CompleteAsync(exhausted[1], Ct)); // the original worker's stale completion
        foreach (var swept in exhausted)
        {
            // Swept rows are final: lease cleared, no direct mailer update reaches them.
            Assert.True(await Admin.ScalarAsync<bool>(db,
                "SELECT lease_token IS NULL AND lease_until IS NULL FROM identity.outbound_messages WHERE id = $1", swept.Id));
            Assert.Equal(0, await AsMailerAsync<int>("UPDATE identity.outbound_messages SET status = 'queued' WHERE id = $1", swept.Id));
            Assert.False(await _queue.DeadLetterAsync(swept, "smtp_4xx", Ct));
        }
    }

    [Fact]
    public async Task Claims_take_only_supported_kinds()
    {
        var reset = await QueueAsync(kind: "password_reset");
        var verification = await QueueAsync();

        Assert.Equal(verification, (await ClaimAsync())!.Id);
        Assert.Null(await ClaimAsync());
        Assert.Equal("queued", await StatusAsync(reset));
    }

    /// <summary>A7 widens nothing for other roles: terminal rows stay unreadable for the runtime and scheduler roles (they
    /// have no table privilege at all), and the control role still sees only its own user's metadata (never a payload) —
    /// its zero count would catch a policy widened to PUBLIC. The enforcing check of the exact policy set (roles
    /// included) is <c>CatalogInvariants</c>.</summary>
    [Fact]
    public async Task Other_roles_gain_no_access_to_terminal_rows()
    {
        await QueueAsync();
        Assert.True(await _queue.CompleteAsync((await ClaimAsync())!, Ct));

        foreach (var login in new[] { db.RuntimeConnectionString, db.SchedulerConnectionString, db.ControlConnectionString })
        {
            await using var connection = new NpgsqlConnection(login);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT count(payload) FROM identity.outbound_messages", connection);
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(Ct));
            Assert.Equal(PermissionDenied, error.SqlState);
        }

        await using var control = new NpgsqlConnection(db.ControlConnectionString);
        await control.OpenAsync(Ct);
        await using var count = new NpgsqlCommand("SELECT count(id) FROM identity.outbound_messages", control);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(Ct))!); // no user scope: none of its rows
    }

    /// <summary>
    /// The superseded check (owner decision D5) counts only live rows. Since A7.6 the mailer can read terminal rows, so its
    /// own status predicate is the only guard: a newer row that was dead-lettered or sent must never make an older valid
    /// message look superseded; a newer live row must.
    /// </summary>
    [Theory]
    [InlineData("dead")]
    [InlineData("sent")]
    public async Task A_newer_terminal_row_never_supersedes_and_a_newer_live_row_does(string terminal)
    {
        await QueueAsync(expiresIn: "1 day");
        var older = (await ClaimAsync())!;
        await QueueAsync(expiresIn: "2 days"); // newer on both the id and the expiry
        var newer = (await ClaimAsync())!;
        Assert.True(terminal == "dead" ? await _queue.DeadLetterAsync(newer, "payload_invalid", Ct) : await _queue.CompleteAsync(newer, Ct));
        Assert.Equal(1L, await VisibleAsync(newer.Id)); // readable (A7.6), so only the SQL keeps it out

        Assert.False(await _queue.HasNewerAsync(older, Ct));

        var live = await QueueAsync(expiresIn: "3 days");
        Assert.True(await _queue.HasNewerAsync(older, Ct));
        Assert.Equal("queued", await StatusAsync(live));
    }

    /// <summary>Starvation guard next to §10.39: terminal rows (now readable) ahead of an eligible row never take the claim.</summary>
    [Fact]
    public async Task Terminal_rows_ahead_never_take_the_claim_slot()
    {
        for (var i = 0; i < 20; i++)
        {
            await QueueAsync();
            var claimed = (await ClaimAsync())!;
            Assert.True(i % 2 == 0 ? await _queue.CompleteAsync(claimed, Ct) : await _queue.DeadLetterAsync(claimed, "payload_invalid", Ct));
        }

        var eligible = await QueueAsync();
        Assert.Equal(eligible, (await ClaimAsync())!.Id);
        Assert.Null(await ClaimAsync());
        Assert.Equal(0, await _queue.SweepExhaustedAsync(50, Ct));
    }
}
