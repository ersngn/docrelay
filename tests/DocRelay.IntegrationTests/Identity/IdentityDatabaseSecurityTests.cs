using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace DocRelay.IntegrationTests.Identity;

/// <summary>
/// The I01-T01 database boundary with the real role logins (no superuser, no SET ROLE). Settings are set directly with
/// <c>set_config</c> to simulate SQL injection or a stolen credential (ADR-015 §10 method). These are the
/// producer-side parts of ADR-015 §10.27/§10.28 plus the D1 account grants; the I01-T04 suite (§10.20–28, §10.39–40)
/// still runs with the relay.
/// </summary>
public sealed class IdentityDatabaseSecurityTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string PermissionDenied = "42501";
    private IsolatedDatabase db = null!;
    private Guid _a;
    private Guid _b;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(IdentityDatabaseSecurityTests));
        _a = await SeedUserAsync("a");
        _b = await SeedUserAsync("b");
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    private async Task<Guid> SeedUserAsync(string name)
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, security_stamp, concurrency_stamp,
                                        phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone)
            VALUES ($1, $2, upper($2), $2, upper($2), 's0', 'c0', false, false, true, 0, 'en', 'UTC')
            """, id, $"{name}-{id:N}@example.test");
        return id;
    }

    /// <summary>One statement as <paramref name="login"/>, in a transaction with the given settings (as an attacker could set them).</summary>
    private static async Task<int> AsRoleAsync(string login, string sql, Guid? userId = null, Guid? workspaceId = null, params object[] values)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var set = new NpgsqlCommand("SELECT set_config('app.user_id', $1, true), set_config('app.workspace_id', $2, true)", connection, transaction))
        {
            set.Parameters.Add(new NpgsqlParameter { Value = userId?.ToString() ?? "" });
            set.Parameters.Add(new NpgsqlParameter { Value = workspaceId?.ToString() ?? "" });
            await set.ExecuteNonQueryAsync(Ct);
        }

#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var affected = sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt32(await command.ExecuteScalarAsync(Ct) ?? 0, System.Globalization.CultureInfo.InvariantCulture)
            : await command.ExecuteNonQueryAsync(Ct);
        await transaction.CommitAsync(Ct);
        return affected;
    }

    private static async Task AssertDeniedAsync(string login, string sql, Guid? userId = null, Guid? workspaceId = null, params object[] values)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => AsRoleAsync(login, sql, userId, workspaceId, values));
        Assert.Equal(PermissionDenied, error.SqlState);
    }

    private const string InsertOutbound = """
        INSERT INTO identity.outbound_messages (id, user_id, kind, recipient_email, locale, payload, key_version, status, attempt_count, max_attempts, available_at, expires_at)
        VALUES ($1, $2, 'email_verification', 'x@example.test', 'en', '\x00'::bytea, 1, $3, 0, 8, now(), now() + interval '1 day')
        """;

    [Theory]
    [InlineData("SELECT count(*) FROM identity.users")]
    [InlineData("SELECT count(*) FROM identity.user_tokens")]
    [InlineData("SELECT count(*) FROM identity.outbound_messages")]
    public async Task The_runtime_role_has_no_identity_access(string sql)
    {
        await AssertDeniedAsync(db.RuntimeConnectionString, sql, _a);
    }

    [Fact]
    public async Task The_control_role_reads_granted_account_columns_and_no_profile_or_lockout_column()
    {
        Assert.Equal(2, await AsRoleAsync(db.ControlConnectionString, "SELECT count(id) FROM identity.users WHERE email_confirmed = false AND locale = 'en'"));

        // I02 (ADR-015 A8.2, owner decision Q3): the credential read path needs password_hash and two_factor_enabled. The
        // database cannot restrict which statement reads them; the single-statement rule is an application guardrail.
        Assert.Equal(0, await AsRoleAsync(db.ControlConnectionString, "SELECT count(password_hash) FROM identity.users"));
        Assert.Equal(2, await AsRoleAsync(db.ControlConnectionString, "SELECT count(*) FROM identity.users WHERE NOT two_factor_enabled"));

        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(*) FROM (SELECT * FROM identity.users) all_columns"); // SELECT * needs ungranted columns
        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(display_name) FROM identity.users");
        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(access_failed_count) FROM identity.users");
        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(lockout_end) FROM identity.users");
        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(phone_number) FROM identity.users");
    }

    [Theory]
    [InlineData("UPDATE identity.users SET email = 'x@example.test' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET normalized_email = 'X@EXAMPLE.TEST' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET lockout_end = now() WHERE id = $1")]
    [InlineData("DELETE FROM identity.users WHERE id = $1")]
    [InlineData("DELETE FROM identity.user_tokens WHERE user_id = $1")]
    [InlineData("UPDATE identity.user_tokens SET user_id = $1")]
    [InlineData("UPDATE identity.outbound_messages SET status = 'sent' WHERE user_id = $1")]
    [InlineData("DELETE FROM identity.outbound_messages WHERE user_id = $1")]
    [InlineData("TRUNCATE identity.users")]
    public async Task The_control_role_cannot_overwrite_credentials_or_delete_anything(string sql)
    {
        await AssertDeniedAsync(db.ControlConnectionString, sql, _a, null, _a);
    }

    private const string Activate =
        "UPDATE identity.users SET email_confirmed = true, password_hash = 'h1', display_name = 'Owner', security_stamp = 's1', concurrency_stamp = 'c1' WHERE id = $1";

    private const string CheckViolation = "23514";

    private static async Task AssertGuardRejectsAsync(string login, string sql, params object[] values)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => AsRoleAsync(login, sql, null, null, values));
        Assert.Equal(CheckViolation, error.SqlState);
    }

    /// <summary>
    /// The one transition the database allows (pending to confirmed with password, name and new stamps). Shown with the
    /// raw control credential on purpose: this is the documented residual risk (A2), a compromised control credential
    /// can activate a still-pending account; the token proof lives in the application.
    /// </summary>
    [Fact]
    public async Task The_control_role_can_perform_only_the_initial_activation()
    {
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, Activate, null, null, _a));
        Assert.Equal("true|Owner", await Admin.ScalarAsync<string>(db, "SELECT email_confirmed || '|' || display_name FROM identity.users WHERE id = $1", _a));
    }

    [Theory]
    // 12: direct overwrite of a confirmed account's password (also combined with the name and new stamps).
    [InlineData("UPDATE identity.users SET password_hash = 'h2' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET password_hash = 'h2', display_name = 'Attacker', security_stamp = 's2', concurrency_stamp = 'c2' WHERE id = $1")]
    // 13: clearing the password or reverting confirmation to reopen activation.
    [InlineData("UPDATE identity.users SET password_hash = NULL WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email_confirmed = false WHERE id = $1")]
    // 14: everything at once (revert + clear), still rejected.
    [InlineData("UPDATE identity.users SET email_confirmed = false, password_hash = NULL, display_name = NULL, security_stamp = 's3', concurrency_stamp = 'c3' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET display_name = 'Renamed' WHERE id = $1")]
    // No equality oracle: naming a protected column is rejected even with the unchanged value.
    [InlineData("UPDATE identity.users SET display_name = 'Owner' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email_confirmed = true WHERE id = $1")]
    // Other write paths fire the same guard.
    [InlineData("INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone) SELECT gen_random_uuid(), user_name, normalized_user_name, email, normalized_email, false, false, true, 0, 'en', 'UTC' FROM identity.users WHERE id = $1 ON CONFLICT (normalized_email) DO UPDATE SET password_hash = 'h9'")]
    [InlineData("MERGE INTO identity.users u USING (SELECT $1::uuid AS id) s ON u.id = s.id WHEN MATCHED THEN UPDATE SET password_hash = 'h9'")]
    public async Task A_confirmed_account_cannot_have_its_credentials_or_confirmation_changed(string sql)
    {
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, Activate, null, null, _a));

        await AssertGuardRejectsAsync(db.ControlConnectionString, sql, _a);
        Assert.Equal("true|h1|Owner", await Admin.ScalarAsync<string>(db,
            "SELECT email_confirmed || '|' || password_hash || '|' || display_name FROM identity.users WHERE id = $1", _a));
    }

    [Theory]
    // A pending account gets a password or name only by activating in the same statement, with fresh stamps.
    [InlineData("UPDATE identity.users SET password_hash = 'h' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET display_name = 'x' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email_confirmed = true, security_stamp = 's1', concurrency_stamp = 'c1' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email_confirmed = true, password_hash = 'h', display_name = 'x' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email_confirmed = true, password_hash = 'h', display_name = 'x', concurrency_stamp = 'c1' WHERE id = $1")]
    // Empty credentials are rejected by the CHECK even in an otherwise valid activation.
    [InlineData("UPDATE identity.users SET email_confirmed = true, password_hash = '', display_name = 'x', security_stamp = 's1', concurrency_stamp = 'c1' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email_confirmed = true, password_hash = 'h', display_name = '   ', security_stamp = 's1', concurrency_stamp = 'c1' WHERE id = $1")]
    public async Task A_pending_account_cannot_receive_credentials_outside_the_activation(string sql)
    {
        await AssertGuardRejectsAsync(db.ControlConnectionString, sql, _a);
        Assert.Equal("false|<null>", await Admin.ScalarAsync<string>(db,
            "SELECT email_confirmed || '|' || coalesce(password_hash, '<null>') FROM identity.users WHERE id = $1", _a));
    }

    private const string InsertColumns =
        "INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone";

    private const string InsertValues = " VALUES (gen_random_uuid(), 'n@example.test', 'N@EXAMPLE.TEST', 'n@example.test', 'N@EXAMPLE.TEST', false, false, true, 0, 'en', 'UTC'";

    [Theory]
    [InlineData(InsertColumns + ", password_hash)" + InsertValues + ", 'h')")]
    [InlineData(InsertColumns + ", email_confirmed)" + InsertValues + ", true)")]
    [InlineData(InsertColumns + ", display_name)" + InsertValues + ", 'x')")]
    [InlineData("ALTER TABLE identity.users DISABLE TRIGGER users_activation_guard")]
    [InlineData("DROP TRIGGER users_activation_guard ON identity.users")]
    [InlineData("SET session_replication_role = replica")]
    [InlineData("CREATE OR REPLACE FUNCTION identity.users_activation_guard() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RETURN NEW; END $f$")]
    public async Task The_control_role_cannot_insert_credentials_or_switch_off_the_guard(string sql)
    {
        await AssertDeniedAsync(db.ControlConnectionString, sql);
    }

    [Fact]
    public async Task Outbound_insert_is_constrained_to_the_server_established_user()
    {
        // §10.27: with uid = A it inserts only for A.
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, InsertOutbound, _a, null, Guid.CreateVersion7(), _a, "queued"));

        await AssertDeniedAsync(db.ControlConnectionString, InsertOutbound, _a, null, Guid.CreateVersion7(), _b, "queued");      // wrong user
        await AssertDeniedAsync(db.ControlConnectionString, InsertOutbound, null, null, Guid.CreateVersion7(), _a, "queued");    // no user scope
        await AssertDeniedAsync(db.ControlConnectionString, InsertOutbound, null, _a, Guid.CreateVersion7(), _a, "queued");      // workspace setting is no bypass
        await AssertDeniedAsync(db.ControlConnectionString, InsertOutbound, _a, null, Guid.CreateVersion7(), _a, "sending");     // only queued rows
    }

    [Fact]
    public async Task The_control_role_cannot_read_payloads_or_other_users_messages()
    {
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, InsertOutbound, _a, null, Guid.CreateVersion7(), _a, "queued"));
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, InsertOutbound, _b, null, Guid.CreateVersion7(), _b, "queued"));

        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(payload) FROM identity.outbound_messages", _a);
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, "SELECT count(id) FROM identity.outbound_messages", _a));
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, "SELECT count(id) FROM identity.outbound_messages", _a, Guid.CreateVersion7()));
        Assert.Equal(0, await AsRoleAsync(db.ControlConnectionString, "SELECT count(id) FROM identity.outbound_messages WHERE user_id = $1", _a, null, _b));
        Assert.Equal(0, await AsRoleAsync(db.ControlConnectionString, "SELECT count(id) FROM identity.outbound_messages"));
    }

    // W01 (ADR-015 A9): the control role reads the registry's directory columns under its directory policy, so the
    // registry row count is no longer denied; its non-directory columns and the tenant tables stay unreachable.
    [Theory]
    [InlineData("SELECT count(billing_country) FROM workspace.workspaces")]
    [InlineData("SELECT count(*) FROM workspace.settings")]
    [InlineData("SELECT count(*) FROM messaging.outbox_messages")]
    [InlineData("SELECT count(*) FROM messaging.dispatch_queue")]
    public async Task The_control_role_cannot_reach_tenant_or_queue_tables(string sql)
    {
        await AssertDeniedAsync(db.ControlConnectionString, sql, _a, Guid.CreateVersion7());
    }

    [Fact]
    public async Task The_mailer_role_exists_only_with_its_delivery_columns()
    {
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString, InsertOutbound, _a, null, Guid.CreateVersion7(), _a, "queued"));

        Assert.Equal(1, await AsRoleAsync(db.MailerConnectionString, "SELECT count(id) FROM identity.outbound_messages WHERE status = 'queued'"));
        await AssertDeniedAsync(db.MailerConnectionString, "SELECT count(user_id) FROM identity.outbound_messages");
        await AssertDeniedAsync(db.MailerConnectionString, "SELECT count(id) FROM identity.users");
        await AssertDeniedAsync(db.MailerConnectionString, InsertOutbound, _a, null, Guid.CreateVersion7(), _a, "queued");
        await AssertDeniedAsync(db.MailerConnectionString, "UPDATE identity.outbound_messages SET payload = '\\x01'::bytea");
    }

    [Theory]
    [InlineData(DatabaseRoles.Control)]
    [InlineData(DatabaseRoles.Mailer)]
    public async Task New_roles_have_the_restricted_attributes_and_own_nothing(string role)
    {
        var facts = await Admin.ScalarAsync<bool[]>(db, """
            SELECT ARRAY[r.rolcanlogin, r.rolsuper, r.rolbypassrls, r.rolcreaterole, r.rolcreatedb, r.rolinherit, r.rolreplication,
                         EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid OR m.roleid = r.oid),
                         EXISTS (SELECT 1 FROM pg_class c WHERE c.relowner = r.oid) OR EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspowner = r.oid),
                         has_database_privilege(r.rolname, current_database(), 'CREATE') OR has_database_privilege(r.rolname, current_database(), 'TEMP'),
                         EXISTS (SELECT 1 FROM pg_db_role_setting s WHERE s.setrole = r.oid)]
            FROM pg_roles r WHERE r.rolname = $1
            """, role);

        Assert.Equal([true, false, false, false, false, false, false, false, false, false, false], facts);
    }

    [Fact]
    public async Task The_control_data_source_refuses_other_roles_and_preset_settings()
    {
        await using (var wrongRole = ControlPlaneDataSource.Create(db.RuntimeConnectionString))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await OpenAsync(wrongRole));
        }

        var preset = new NpgsqlConnectionStringBuilder(db.ControlConnectionString) { Options = $"-c app.user_id={_a}" };
        await using var withPreset = ControlPlaneDataSource.Create(preset.ConnectionString);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await OpenAsync(withPreset));
    }

    [Fact]
    public async Task The_user_setting_is_transaction_local_and_never_reaches_the_next_pooled_use()
    {
        // One physical connection: the second transaction necessarily reuses the first one's connection.
        await using var source = ControlPlaneDataSource.Create(db.ControlConnectionString, DataSourceLimits.Pinned(maxPoolSize: 1));
        await using var context = SettingProbe.CreateContext();
        await using var transaction = new ControlPlaneTransaction(source, [new SettingProbe(context)], NullLogger<ControlPlaneTransaction>.Instance);

        Assert.Equal(_a.ToString(), await transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_a),
            async ct => TransactionOutcome.Commit(await SettingProbe.UserSettingAsync(context, ct)), Ct));
        // Sequential reuse in the same scope: an unscoped transaction sees no user, on the same pooled connection.
        Assert.Equal("", await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped,
            async ct => TransactionOutcome.Rollback(await SettingProbe.UserSettingAsync(context, ct)), Ct));
        // No switching to another account within a scope.
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ExecuteAsync(ControlPlaneTransactionOptions.ForUser(_b),
            _ => Task.FromResult(TransactionOutcome.Rollback(0)), Ct));

        await using var fresh = new ControlPlaneTransaction(source, [new SettingProbe(context)], NullLogger<ControlPlaneTransaction>.Instance);
        Assert.Equal("", await fresh.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped,
            async ct => TransactionOutcome.Rollback(await SettingProbe.UserSettingAsync(context, ct)), Ct));
    }

    private static async Task OpenAsync(ControlPlaneDataSource source)
    {
        await using var transaction = new ControlPlaneTransaction(source, [], NullLogger<ControlPlaneTransaction>.Instance);
        await transaction.ExecuteAsync(ControlPlaneTransactionOptions.Unscoped, _ => Task.FromResult(TransactionOutcome.Rollback(0)), Ct);
    }
}
