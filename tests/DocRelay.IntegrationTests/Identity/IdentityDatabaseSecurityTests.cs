using DocRelay.BuildingBlocks.Infrastructure.ControlPlane;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Microsoft.EntityFrameworkCore;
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
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, email_confirmed, password_hash,
                                        phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, display_name, locale, time_zone)
            VALUES ($1, $2, upper($2), $2, upper($2), false, 'synthetic-hash', false, false, true, 0, 'Synthetic', 'en', 'UTC')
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
    public async Task The_control_role_reads_granted_account_columns_but_never_password_hash()
    {
        Assert.Equal(2, await AsRoleAsync(db.ControlConnectionString, "SELECT count(id) FROM identity.users WHERE email_confirmed = false AND locale = 'en'"));

        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(password_hash) FROM identity.users");
        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(*) FROM (SELECT * FROM identity.users) all_columns"); // SELECT * needs ungranted columns
        await AssertDeniedAsync(db.ControlConnectionString, "SELECT count(display_name) FROM identity.users");
    }

    [Theory]
    [InlineData("UPDATE identity.users SET password_hash = 'x' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET email = 'x@example.test' WHERE id = $1")]
    [InlineData("UPDATE identity.users SET display_name = 'x' WHERE id = $1")]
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

    [Fact]
    public async Task The_control_role_may_only_confirm_an_email_and_rotate_stamps()
    {
        Assert.Equal(1, await AsRoleAsync(db.ControlConnectionString,
            "UPDATE identity.users SET email_confirmed = true, security_stamp = 's', concurrency_stamp = 'c' WHERE id = $1", null, null, _a));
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

    [Theory]
    [InlineData("SELECT count(*) FROM workspace.workspaces")]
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
        // One physical connection: the second unit of work necessarily reuses the first one's connection.
        var single = new NpgsqlConnectionStringBuilder(db.ControlConnectionString) { MaxPoolSize = 1 }.ConnectionString;
        await using var source = ControlPlaneDataSource.Create(single);

        var scope = new ControlPlaneScope();
        scope.EnterUser(_a);
        await using (var first = new ControlPlaneUnitOfWork(source, scope))
        {
            await first.BeginAsync(Ct);
            Assert.Equal(_a.ToString(), await UserSettingAsync(first));
            await first.CommitAsync(Ct);
        }

        await using var second = new ControlPlaneUnitOfWork(source, new ControlPlaneScope());
        await second.BeginAsync(Ct);
        Assert.Equal("", await UserSettingAsync(second));
        await second.RollbackAsync();
        Assert.Throws<InvalidOperationException>(() => scope.EnterUser(_b)); // no switching within a scope
    }

    private static async Task OpenAsync(ControlPlaneDataSource source)
    {
        await using var unitOfWork = new ControlPlaneUnitOfWork(source, new ControlPlaneScope());
        await unitOfWork.BeginAsync(Ct);
    }

    private static async Task<string> UserSettingAsync(ControlPlaneUnitOfWork unitOfWork)
    {
        var options = new DbContextOptionsBuilder<IdentityModuleDbContext>()
            .UseModuleNpgsql("Host=enlisted-only", IdentityModuleDbContext.SchemaName).Options;
        await using var context = new IdentityModuleDbContext(options);
        await unitOfWork.EnlistAsync(context, Ct);
        var values = await context.Database.SqlQuery<string>($"SELECT coalesce(current_setting('app.user_id', true), '') AS \"Value\"").ToListAsync(Ct);
        return values.Single();
    }
}
