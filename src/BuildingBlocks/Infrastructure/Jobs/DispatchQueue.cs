using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The scheduler's own pooled data source (ADR-016 §1). Every physical connection is refused unless it is
/// exactly <c>docrelay_scheduler</c>: no SUPERUSER / BYPASSRLS / CREATEROLE / CREATEDB, no memberships, owns
/// nothing, and no preset <c>app.workspace_id</c> / <c>app.user_id</c>. It never shares a pool with the runtime role.
/// </summary>
public sealed class SchedulerDataSource : IAsyncDisposable, IDisposable
{
    internal const string RoleCheckSql = """
        SELECT session_user = $1 AND current_user = session_user
           AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member = r.oid OR m.roleid = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname = current_database() AND d.datdba = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspowner = r.oid)
           AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.relowner = r.oid)
           AND coalesce(current_setting('app.workspace_id', true), '') = ''
           AND coalesce(current_setting('app.user_id', true), '') = ''
        FROM pg_catalog.pg_roles r WHERE r.rolname = session_user
        """;

    private SchedulerDataSource(NpgsqlDataSource dataSource) => DataSource = dataSource;

    internal NpgsqlDataSource DataSource { get; }

    public static SchedulerDataSource Create(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        var settings = builder.ConnectionStringBuilder;
        settings.Enlist = false;
        settings.NoResetOnClose = false;
        settings.Multiplexing = false;
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        builder.UsePhysicalConnectionInitializer(Verify, VerifyAsync);
        return new SchedulerDataSource(builder.Build());
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();

    private static void Verify(NpgsqlConnection connection)
    {
        using var command = Check(connection);
        ThrowUnlessVerified(command.ExecuteScalar());
    }

    private static async Task VerifyAsync(NpgsqlConnection connection)
    {
        await using var command = Check(connection);
        ThrowUnlessVerified(await command.ExecuteScalarAsync().ConfigureAwait(false));
    }

    private static NpgsqlCommand Check(NpgsqlConnection connection)
    {
        var command = new NpgsqlCommand(RoleCheckSql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Scheduler });
        return command;
    }

    private static void ThrowUnlessVerified(object? verified)
    {
        if (verified is not true)
        {
            throw new InvalidOperationException(
                $"Scheduler credentials must belong to the restricted role '{DatabaseRoles.Scheduler}' without elevated attributes, " +
                "memberships, ownership or preset settings; refusing to open scheduler connections (fail closed).");
        }
    }
}

public sealed class JobRuntimeOptions
{
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Pointers claimed per claim statement. The orchestrator claims one at a time (M1: a slow job must not
    /// burn the lease of other tenants' pointers waiting in the same batch).</summary>
    public int ClaimBatch { get; set; } = 20;

    /// <summary>Upper bound of jobs one orchestrator cycle processes.</summary>
    public int MaxJobsPerCycle { get; set; } = 20;

    public int FinalizeBatch { get; set; } = 10;

    public int MaxAttempts { get; set; } = 8;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A lease must have at least this much time left to verify (ADR-016 §4.4; default lease / 3).</summary>
    public TimeSpan LeaseMargin => TimeSpan.FromTicks(Lease.Ticks / 3);
}

/// <summary>
/// Queue metadata operations on the scheduler connection only (ADR-016 §4). Claims use a locking CTE: it is
/// evaluated exactly once, so <c>LIMIT</c> bounds the claim (a <c>WHERE id IN (SELECT … LIMIT … FOR UPDATE)</c>
/// form can be re-evaluated by the planner and claim more rows than the limit). No tenant data is reachable here:
/// the role holds no privilege on any other relation. Every statement is parameterized.
/// </summary>
public sealed class DispatchQueueClient(SchedulerDataSource dataSource, JobRuntimeOptions options) : ILeaseVerifier
{
    private const string Returning = "RETURNING q.id, q.workspace_hint_id, q.job_id, q.lease_token, q.attempt_count, q.max_attempts";

    public Task<IReadOnlyList<ClaimedPointer>> ClaimEligibleAsync(CancellationToken cancellationToken) =>
        ClaimEligibleAsync(options.ClaimBatch, cancellationToken);

    public Task<IReadOnlyList<ClaimedPointer>> ClaimEligibleAsync(int batch, CancellationToken cancellationToken) =>
        ClaimAsync($"""
            WITH candidates AS (
              SELECT id FROM messaging.dispatch_queue
              WHERE attempt_count < max_attempts
                AND ((status = 'queued' AND available_at <= now()) OR (status = 'running' AND lease_until < now()))
              ORDER BY available_at, id
              LIMIT $2
              FOR UPDATE SKIP LOCKED)
            UPDATE messaging.dispatch_queue q
            SET status = 'running', lease_token = gen_random_uuid(), lease_until = now() + $1, attempt_count = q.attempt_count + 1
            FROM candidates c WHERE q.id = c.id
            {Returning}
            """, batch, cancellationToken);

    /// <summary>Bounded, separate claim of exhausted expired pointers; they go only to finalization (ADR-016 §4.2).</summary>
    public Task<IReadOnlyList<ClaimedPointer>> ClaimExhaustedAsync(CancellationToken cancellationToken) =>
        ClaimAsync($"""
            WITH candidates AS (
              SELECT id FROM messaging.dispatch_queue
              WHERE status = 'running' AND lease_until < now() AND attempt_count >= max_attempts
              ORDER BY lease_until, id
              LIMIT $2
              FOR UPDATE SKIP LOCKED)
            UPDATE messaging.dispatch_queue q
            SET lease_token = gen_random_uuid(), lease_until = now() + $1
            FROM candidates c WHERE q.id = c.id
            {Returning}
            """, options.FinalizeBatch, cancellationToken);

    public Task<bool> RenewAsync(ClaimedPointer pointer, CancellationToken cancellationToken) =>
        AffectsOneAsync("""
            UPDATE messaging.dispatch_queue SET lease_until = now() + $3
            WHERE id = $1 AND lease_token = $2 AND status = 'running'
            """, pointer, cancellationToken, options.Lease);

    public Task<bool> CompleteAsync(ClaimedPointer pointer, JobStatus terminal, CancellationToken cancellationToken)
    {
        if (!JobStatuses.IsTerminal(terminal))
        {
            throw new ArgumentOutOfRangeException(nameof(terminal), "Queue completion needs a terminal status.");
        }

        return AffectsOneAsync("""
            UPDATE messaging.dispatch_queue SET status = $3, lease_token = NULL, lease_until = NULL
            WHERE id = $1 AND lease_token = $2 AND status = 'running'
            """, pointer, cancellationToken, JobStatuses.ToWire(terminal));
    }

    public Task<bool> RetryAsync(ClaimedPointer pointer, TimeSpan delay, CancellationToken cancellationToken) =>
        AffectsOneAsync("""
            UPDATE messaging.dispatch_queue
            SET status = 'queued', available_at = now() + $3, lease_token = NULL, lease_until = NULL
            WHERE id = $1 AND lease_token = $2 AND status = 'running' AND attempt_count < max_attempts
            """, pointer, cancellationToken, delay);

    /// <summary>ADR-016 §4.4: the pointer, hint, job and token hold a live lease with at least the margin left.</summary>
    public async Task<bool> IsHeldAsync(ClaimedPointer pointer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM messaging.dispatch_queue
              WHERE id = $1 AND workspace_hint_id = $2 AND job_id = $3
                AND status = 'running' AND lease_token = $4 AND attempt_count = $6 AND lease_until > now() + $5)
            """, connection);
        command.CommandTimeout = 5;
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.PointerId });
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.WorkspaceHintId });
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.JobId });
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.LeaseToken });
        command.Parameters.Add(new NpgsqlParameter { Value = options.LeaseMargin });
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.Attempt });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private async Task<IReadOnlyList<ClaimedPointer>> ClaimAsync(string sql, int batch, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL defined above; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = options.Lease });
        command.Parameters.Add(new NpgsqlParameter { Value = batch });
        var claimed = new List<ClaimedPointer>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            claimed.Add(new ClaimedPointer(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetInt32(4), reader.GetInt32(5)));
        }

        return claimed;
    }

    private async Task<bool> AffectsOneAsync(string sql, ClaimedPointer pointer, CancellationToken cancellationToken, object third)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.PointerId });
        command.Parameters.Add(new NpgsqlParameter { Value = pointer.LeaseToken });
        command.Parameters.Add(new NpgsqlParameter { Value = third });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}
