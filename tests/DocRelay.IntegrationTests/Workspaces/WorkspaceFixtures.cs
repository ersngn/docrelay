using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Npgsql;

namespace DocRelay.IntegrationTests.Workspaces;

/// <summary>
/// W01 test fixtures. Rows are written through the administrator connection of the isolated database (test setup only);
/// the statements the tests run as a real role are the constants below, always with bind parameters and application-side
/// UUIDv7 ids (PostgreSQL 17 has no <c>uuidv7()</c>).
/// </summary>
internal static class WorkspaceFixtures
{
    /// <summary>$1 id, $2 slug.</summary>
    public const string InsertRegistry = """
        INSERT INTO workspace.workspaces (id, name, slug, locale, time_zone, billing_country, currency, region_code)
        VALUES ($1, 'Synthetic', $2, 'en', 'Etc/UTC', 'TR', 'TRY', 'unassigned')
        """;

    /// <summary>$1 workspace, $2 user, $3 id.</summary>
    public const string InsertMembership = "INSERT INTO workspace.memberships (id, workspace_id, user_id, role) VALUES ($3, $1, $2, 'owner')";

    /// <summary>$1 workspace, $2 id.</summary>
    public const string InsertSettings = "INSERT INTO workspace.settings (id, workspace_id, locale) VALUES ($2, $1, 'en')";

    /// <summary>$1 user, $2 key, $3 reserved workspace id, $4 status, $5 id.</summary>
    public const string InsertReservation = """
        INSERT INTO workspace.creation_requests (id, user_id, idempotency_key, request_hash, created_workspace_id, status, lease_token, lease_until, expires_at)
        VALUES ($5, $1, $2, decode(repeat('ab', 32), 'hex'), $3, $4, gen_random_uuid(), now() + interval '2 minutes', now() + interval '1 day')
        """;

    public static object[] Membership(Guid workspace, Guid user) => [workspace, user, Guid.CreateVersion7()];

    public static object[] Settings(Guid workspace) => [workspace, Guid.CreateVersion7()];

    public static object[] Reservation(Guid user, string key, Guid reserved, string status) => [user, key, reserved, status, Guid.CreateVersion7()];

    public static async Task<Guid> SeedUserAsync(IDatabaseEndpoints db, string name)
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, security_stamp, concurrency_stamp,
                                        phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone)
            VALUES ($1, $2, upper($2), $2, upper($2), 's0', 'c0', false, false, true, 0, 'en', 'UTC')
            """, id, $"{name}-{id:N}@example.test");
        return id;
    }

    /// <summary>A workspace with its active owner membership and settings (administrator fixture; the API path is tested separately).</summary>
    public static async Task<Guid> SeedWorkspaceAsync(IDatabaseEndpoints db, Guid owner, string role = "owner", string status = "active")
    {
        var id = Guid.CreateVersion7();
        await Admin.ExecAsync(db, InsertRegistry, id, $"synthetic-{id:N}");
        await Admin.ExecAsync(db, "INSERT INTO workspace.memberships (id, workspace_id, user_id, role, status) VALUES ($3, $1, $2, $4, $5)",
            id, owner, Guid.CreateVersion7(), role, status);
        await Admin.ExecAsync(db, InsertSettings, Settings(id));
        return id;
    }

    public static Task AddMemberAsync(IDatabaseEndpoints db, Guid workspace, Guid user, string role, string status = "active") =>
        Admin.ExecAsync(db, "INSERT INTO workspace.memberships (id, workspace_id, user_id, role, status) VALUES ($3, $1, $2, $4, $5)",
            workspace, user, Guid.CreateVersion7(), role, status);

    public static async Task SeedReservationAsync(IDatabaseEndpoints db, Guid user, string key, Guid reserved, string status)
    {
        await Admin.ExecAsync(db, """
            INSERT INTO workspace.creation_requests (id, user_id, idempotency_key, request_hash, created_workspace_id, status, status_code, lease_token, lease_until, expires_at, completed_at)
            VALUES ($5, $1, $2, decode(repeat('ab', 32), 'hex'), $3, $4,
                    CASE WHEN $4 = 'completed' THEN 201 END, CASE WHEN $4 = 'pending' THEN gen_random_uuid() END,
                    CASE WHEN $4 = 'pending' THEN now() + interval '2 minutes' END, now() + interval '1 day',
                    CASE WHEN $4 = 'completed' THEN now() END)
            """, Reservation(user, key, reserved, status));
    }

    /// <summary>Waits until the backend is blocked on a lock (deterministic synchronization through pg_stat_activity).</summary>
    public static async Task WaitUntilBlockedAsync(IDatabaseEndpoints db, int backendPid)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (await Admin.ScalarAsync<long>(db, "SELECT count(*) FROM pg_stat_activity WHERE pid = $1 AND wait_event_type = 'Lock'", backendPid) == 1)
            {
                return;
            }

            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.Fail($"Backend {backendPid} never waited on a lock.");
    }
}

/// <summary>
/// One statement as a real role login, in its own transaction, with <c>app.user_id</c> and <c>app.workspace_id</c> set
/// directly by <c>set_config</c> (as an attacker with the credential could).
/// </summary>
internal static class RoleSql
{
    private const string PermissionDenied = "42501";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<long> ScalarAsync(string login, string sql, Guid? user = null, Guid? workspace = null, params object[] values)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await SetOnAsync(connection, transaction, user, workspace);
        await using var command = Command(connection, transaction, sql, values);
        var result = Convert.ToInt64(await command.ExecuteScalarAsync(Ct) ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
        await transaction.CommitAsync(Ct);
        return result;
    }

    public static async Task<long> ExecAsync(string login, string sql, Guid? user = null, Guid? workspace = null, bool rollback = false, params object[] values)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await SetOnAsync(connection, transaction, user, workspace);
        var affected = await RunOnAsync(connection, transaction, sql, values);
        if (rollback)
        {
            await transaction.RollbackAsync(Ct);
        }
        else
        {
            await transaction.CommitAsync(Ct);
        }

        return affected;
    }

    public static async Task<List<Guid>> IdsAsync(string login, string sql, Guid? user = null, Guid? workspace = null, params object[] values)
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await SetOnAsync(connection, transaction, user, workspace);
        var ids = await ReadIdsAsync(Command(connection, transaction, sql, values));
        await transaction.CommitAsync(Ct);
        return ids;
    }

    /// <summary>On an already open connection (pool-reuse tests): one transaction with only the workspace scope set.</summary>
    public static async Task<List<Guid>> IdsOnAsync(NpgsqlConnection connection, string sql, Guid? workspace)
    {
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        if (workspace is { } id)
        {
            await SetOnAsync(connection, transaction, null, id);
        }

        var ids = await ReadIdsAsync(Command(connection, transaction, sql, []));
        await transaction.CommitAsync(Ct);
        return ids;
    }

    public static async Task<PostgresException> DeniedAsync(string login, string sql, Guid? user = null, Guid? workspace = null, params object[] values)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(login, sql, user, workspace, rollback: true, values));
        Assert.Equal(PermissionDenied, error.SqlState);
        return error;
    }

    public static Task AssertDeniedAsync(string login, string sql, Guid? user = null, Guid? workspace = null, params object[] values) =>
        DeniedAsync(login, sql, user, workspace, values);

    public static async Task SetOnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid? user, Guid? workspace)
    {
        await using var set = new NpgsqlCommand("SELECT set_config('app.user_id', $1, true), set_config('app.workspace_id', $2, true)", connection, transaction);
        set.Parameters.Add(new NpgsqlParameter { Value = user?.ToString() ?? "" });
        set.Parameters.Add(new NpgsqlParameter { Value = workspace?.ToString() ?? "" });
        await set.ExecuteNonQueryAsync(Ct);
    }

    public static async Task<int> RunOnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, object[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        return sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt32(await command.ExecuteScalarAsync(Ct) ?? 0, System.Globalization.CultureInfo.InvariantCulture)
            : await command.ExecuteNonQueryAsync(Ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, object[] values)
    {
#pragma warning disable CA2100 // test-only constant SQL; values are bind parameters
        var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }

    private static async Task<List<Guid>> ReadIdsAsync(NpgsqlCommand command)
    {
        await using (command)
        {
            var ids = new List<Guid>();
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                ids.Add(reader.GetGuid(0));
            }

            return ids;
        }
    }
}
