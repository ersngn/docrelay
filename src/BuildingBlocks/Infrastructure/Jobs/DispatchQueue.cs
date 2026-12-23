using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The scheduler's own pooled data source (ADR-016 §1). Every physical connection is refused unless it is
/// exactly <c>docrelay_scheduler</c>: no SUPERUSER / BYPASSRLS / CREATEROLE / CREATEDB, no memberships, owns
/// nothing, and no preset <c>app.workspace_id</c> / <c>app.user_id</c>. It never shares a pool with the runtime role.
/// The settings and the check itself are applied by the shared <see cref="RoleVerifyingDataSource"/> (P1-C).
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

    private static readonly RoleVerifyingDataSource.Verification Verification = new(
        DatabaseRoles.Scheduler,
        RoleCheckSql,
        $"Scheduler credentials must belong to the restricted role '{DatabaseRoles.Scheduler}' without elevated attributes, " +
        "memberships, ownership or preset settings; refusing to open scheduler connections (fail closed).");

    private SchedulerDataSource(NpgsqlDataSource dataSource, DataSourceLimits limits)
    {
        DataSource = dataSource;
        Limits = limits;
    }

    internal NpgsqlDataSource DataSource { get; }

    /// <summary>The limits this data source was built with.</summary>
    internal DataSourceLimits Limits { get; }

    public static SchedulerDataSource Create(string connectionString) =>
        Create(connectionString, DataSourceLimits.Pinned(HostDatabaseLimits.SchedulerPoolSize));

    /// <summary>Only tests pass other limits than the pinned ones.</summary>
    internal static SchedulerDataSource Create(string connectionString, DataSourceLimits limits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return new SchedulerDataSource(RoleVerifyingDataSource.Build(connectionString, Verification, limits), limits);
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();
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

    /// <summary>The waits between the tries to record a result after an external step (Amendment A2): only the recording is
    /// repeated, never the step.</summary>
    public IReadOnlyList<TimeSpan> RecordingRetryDelays { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>How long after its time limit a provider call may still return its result (closing its connection, for example); then
    /// the runtime stops waiting for it and its outcome is unknown (Amendment A2).</summary>
    public TimeSpan ExecutionGrace { get; set; } = TimeSpan.FromSeconds(30);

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
    private const string Returning = "RETURNING q.id, q.workspace_hint_id, q.job_id, q.lease_token, q.attempt_count, q.max_attempts, q.lane";

    public Task<IReadOnlyList<ClaimedPointer>> ClaimEligibleAsync(CancellationToken cancellationToken) =>
        ClaimEligibleAsync(options.ClaimBatch, cancellationToken);

    public Task<IReadOnlyList<ClaimedPointer>> ClaimEligibleAsync(int batch, CancellationToken cancellationToken) =>
        ClaimEligibleAsync(batch, JobLane.Default, cancellationToken);

    /// <summary>One lane only, in both branches: due queued pointers and expired running ones (Amendment A2).</summary>
    public Task<IReadOnlyList<ClaimedPointer>> ClaimEligibleAsync(int batch, JobLane lane, CancellationToken cancellationToken) =>
        ClaimAsync($"""
            WITH candidates AS (
              SELECT id FROM messaging.dispatch_queue
              WHERE lane = $3 AND attempt_count < max_attempts
                AND ((status = 'queued' AND available_at <= now()) OR (status = 'running' AND lease_until < now()))
              ORDER BY available_at, id
              LIMIT $2
              FOR UPDATE SKIP LOCKED)
            UPDATE messaging.dispatch_queue q
            SET status = 'running', lease_token = gen_random_uuid(), lease_until = now() + $1, attempt_count = q.attempt_count + 1
            FROM candidates c WHERE q.id = c.id
            {Returning}
            """, batch, lane, cancellationToken);

    /// <summary>Bounded, separate claim of exhausted expired pointers of every lane; they go only to finalization, which needs no
    /// provider (ADR-016 §4.2, Amendment A2).</summary>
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
            """, options.FinalizeBatch, lane: null, cancellationToken);

    public Task<bool> RenewAsync(ClaimedPointer pointer, CancellationToken cancellationToken) => RenewAsync(pointer, options.Lease, cancellationToken);

    /// <summary>ADR-016 §4.3 with a given length (N01-R1): the lease then ends <paramref name="length"/> from now or later, by the database's
    /// clock. A renewal never shortens a lease (Amendment A3), also one that the server runs after a longer one.</summary>
    internal Task<bool> RenewAsync(ClaimedPointer pointer, TimeSpan length, CancellationToken cancellationToken) =>
        AffectsOneAsync("""
            UPDATE messaging.dispatch_queue SET lease_until = GREATEST(lease_until, now() + $3)
            WHERE id = $1 AND lease_token = $2 AND status = 'running'
            """, pointer, length, cancellationToken);

    public Task<bool> CompleteAsync(ClaimedPointer pointer, JobStatus terminal, CancellationToken cancellationToken)
    {
        if (!JobStatuses.IsTerminal(terminal))
        {
            throw new ArgumentOutOfRangeException(nameof(terminal), "Queue completion needs a terminal status.");
        }

        return AffectsOneAsync("""
            UPDATE messaging.dispatch_queue SET status = $3, lease_token = NULL, lease_until = NULL
            WHERE id = $1 AND lease_token = $2 AND status = 'running'
            """, pointer, JobStatuses.ToWire(terminal), cancellationToken);
    }

    public Task<bool> RetryAsync(ClaimedPointer pointer, TimeSpan delay, CancellationToken cancellationToken) =>
        AffectsOneAsync("""
            UPDATE messaging.dispatch_queue
            SET status = 'queued', available_at = now() + $3, lease_token = NULL, lease_until = NULL
            WHERE id = $1 AND lease_token = $2 AND status = 'running' AND attempt_count < max_attempts
            """, pointer, delay, cancellationToken);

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

    private async Task<IReadOnlyList<ClaimedPointer>> ClaimAsync(string sql, int batch, JobLane? lane, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL defined above; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = options.Lease });
        command.Parameters.Add(new NpgsqlParameter { Value = batch });
        if (lane is { } claimed)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = JobLanes.ToWire(claimed) });
        }

        var pointers = new List<ClaimedPointer>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            pointers.Add(new ClaimedPointer(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetInt32(4), reader.GetInt32(5))
            {
                Lane = JobLanes.FromWire(reader.GetString(6)),
            });
        }

        return pointers;
    }

    private async Task<bool> AffectsOneAsync(string sql, ClaimedPointer pointer, object third, CancellationToken cancellationToken)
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
