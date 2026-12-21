using System.Text.Json;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Messaging;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Application.Security;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Infrastructure.Cqrs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocRelay.BuildingBlocks.Infrastructure.Jobs;

/// <summary>
/// The one builder of a delivery job (U01 design §5.4 step 5, focused review R-5), used by both <see cref="OutboxPublishJob"/> and
/// the consumer catch-up: job type, resource id, the key <c>deliver:{outbox:N}:{consumer}</c> and the payload <c>{"consumer":…}</c>
/// that <see cref="EventDeliveryJob"/> reads. A divergence between the two paths is therefore impossible.
/// </summary>
public static class DeliveryJobs
{
    public static string Key(Guid outboxId, string consumer) => $"deliver:{outboxId:N}:{consumer}";

    public static string Payload(string consumer) => JsonSerializer.Serialize(new { consumer });

    internal static JobRow For(Guid jobId, Guid workspaceId, Guid outboxId, string consumer, DateTimeOffset now) =>
        Outbox.NewJob(jobId, workspaceId, MessagingJobTypes.EventDeliver, outboxId, Key(outboxId, consumer), Payload(consumer), now);
}

/// <summary>A reviewed catch-up subscription (ADR-016 Amendment A1): an event type and a consumer of it, kept in step with the scheduler policies.</summary>
public sealed record CatchUpSubscription(string EventType, string Consumer);

public static class ConsumerCatchUpServiceCollectionExtensions
{
    /// <summary>Subscribes <paramref name="consumer"/> of <paramref name="eventType"/> to the catch-up (the module that owns the consumer calls it).</summary>
    public static IServiceCollection AddConsumerCatchUp(this IServiceCollection services, string eventType, string consumer)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        services.AddSingleton(new CatchUpSubscription(eventType, consumer));
        return services;
    }

    /// <summary>The Worker-only catch-up runtime: scheduler metadata queries, the two System requests and their authorizer, the runner.</summary>
    internal static IServiceCollection AddConsumerCatchUpRuntime(this IServiceCollection services)
    {
        services.AddSingleton<CatchUpQueries>();
        services.AddSingleton<ConsumerCatchUp>();
        services.AddCommandHandler<ScheduleCatchUpCommand, int, ScheduleCatchUpHandler>();
        services.AddQueryHandler<VerifyCatchUpQuery, CatchUpVerification, VerifyCatchUpHandler>();
        services.AddRequestAuthorizer<ScheduleCatchUpCommand, CatchUpAuthorizer>();
        services.AddRequestAuthorizer<VerifyCatchUpQuery, CatchUpAuthorizer>();
        return services;
    }
}

/// <summary>One status bucket (U01 design §5.4.7): every outbox row of the subscribed type is in exactly one.</summary>
public enum CatchUpBucket
{
    Unpublished,
    Recorded,
    Pending,
    Dead,
    Missing,
    Anomalous,
}

/// <summary>Bucket counts for the backfill set (ids before the cutover) and for all rows of the type, and the workspace counts of both.</summary>
public sealed record CatchUpStatus(IReadOnlyDictionary<CatchUpBucket, long> Set, IReadOnlyDictionary<CatchUpBucket, long> All, long SetWorkspaces,
    long Workspaces)
{
    public long SetTotal => Set.Values.Sum();

    public long AllTotal => All.Values.Sum();

    public long Count(CatchUpBucket bucket, bool set) => (set ? Set : All).GetValueOrDefault(bucket);
}

/// <summary>
/// The scheduler-connection metadata reads of the catch-up (U01 design §5.4 steps 3, 4 and 7; ADR-016 Amendment A1). Each statement
/// sees only the subscribed pair (column grants and narrowed policies): ids, workspace ids, types, statuses and delivery keys —
/// never a payload. Reviewed statements RS-60 to RS-64.
/// </summary>
public sealed class CatchUpQueries(SchedulerDataSource dataSource)
{
    /// <summary>Namespace of the catch-up advisory locks (session lock per pass, transaction lock per workspace and consumer).</summary>
    public const int LockNamespace = 0x0CA7_C40;

    /// <summary>Namespace of the session lock of one pass (separate from the per-workspace keys, which may hash to any value).</summary>
    public const int PassLockNamespace = 0x0CA7_C41;

    // A published outbox row of the type with no inbox row for the consumer and no delivery job with the exact C# key.
    private const string MissingPredicate = """
        o.event_type = $1 AND o.status = 'published'
          AND NOT EXISTS (SELECT 1 FROM messaging.inbox_messages i
                          WHERE i.workspace_id = o.workspace_id AND i.consumer = $2 AND i.message_id = o.id)
          AND NOT EXISTS (SELECT 1 FROM messaging.jobs j
                          WHERE j.workspace_id = o.workspace_id
                            AND j.idempotency_key = 'deliver:' || replace(o.id::text, '-', '') || ':' || $2)
        """;

    /// <summary>RS-60: workspaces with missing rows, oldest missing first, at most <paramref name="limit"/>.</summary>
    public async Task<IReadOnlyList<Guid>> DiscoverAsync(CatchUpSubscription subscription, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return await ReadGuidsAsync($"""
            SELECT o.workspace_id FROM messaging.outbox_messages o
            WHERE {MissingPredicate}
            GROUP BY o.workspace_id ORDER BY min(o.id::text COLLATE "C"), o.workspace_id LIMIT $3
            """, cancellationToken, subscription.EventType, subscription.Consumer, limit).ConfigureAwait(false);
    }

    /// <summary>RS-61: whether <paramref name="workspaceId"/> has at least one missing row (the authorizer's re-verification).</summary>
    public async Task<bool> HasMissingAsync(Guid workspaceId, CatchUpSubscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return await ReadBoolAsync($"""
            SELECT EXISTS (SELECT 1 FROM messaging.outbox_messages o WHERE o.workspace_id = $3 AND {MissingPredicate})
            """, cancellationToken, subscription.EventType, subscription.Consumer, workspaceId).ConfigureAwait(false);
    }

    /// <summary>RS-61: whether <paramref name="workspaceId"/> has any row of the subscribed type (the verification's re-verification).</summary>
    public async Task<bool> HasRowsAsync(Guid workspaceId, CatchUpSubscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return await ReadBoolAsync("""
            SELECT EXISTS (SELECT 1 FROM messaging.outbox_messages WHERE workspace_id = $2 AND event_type = $1)
            """, cancellationToken, subscription.EventType, workspaceId).ConfigureAwait(false);
    }

    /// <summary>
    /// RS-62: the six buckets for the set (ids before the cutover, see <see cref="CutoverBound"/>; every row when no cutover is given) and
    /// for all rows, the independently counted totals and the set's workspace count, in one statement (one snapshot, so
    /// concurrent deliveries cannot break the sums).
    /// </summary>
    public async Task<CatchUpStatus> StatusAsync(CatchUpSubscription subscription, DateTimeOffset? cutover, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            WITH typed AS (
              SELECT o.id, o.workspace_id, o.status,
                     ($3::uuid IS NULL OR uuid_extract_version(o.id) IS DISTINCT FROM 7 OR o.id < $3::uuid) AS in_set
              FROM messaging.outbox_messages o WHERE o.event_type = $1),
            rows AS (
              SELECT t.in_set,
                     CASE
                       WHEN EXISTS (SELECT 1 FROM messaging.inbox_messages i
                                    WHERE i.workspace_id = t.workspace_id AND i.consumer = $2 AND i.message_id = t.id) THEN 'recorded'
                       WHEN t.status <> 'published' THEN 'unpublished'
                       ELSE COALESCE((SELECT CASE WHEN j.status IN ('queued', 'running', 'failed') THEN 'pending'
                                                  WHEN j.status IN ('dead', 'cancelled') THEN 'dead'
                                                  ELSE 'anomalous' END
                                      FROM messaging.jobs j
                                      WHERE j.workspace_id = t.workspace_id
                                        AND j.idempotency_key = 'deliver:' || replace(t.id::text, '-', '') || ':' || $2), 'missing')
                     END AS bucket
              FROM typed t)
            SELECT 'b' AS kind, in_set, bucket, count(*) FROM rows GROUP BY in_set, bucket
            UNION ALL SELECT 't', true, 'all', count(*) FROM typed
            UNION ALL SELECT 't', true, 'set', count(*) FROM typed WHERE in_set
            UNION ALL SELECT 't', true, 'set_workspaces', count(DISTINCT workspace_id) FROM typed WHERE in_set
            UNION ALL SELECT 't', true, 'workspaces', count(DISTINCT workspace_id) FROM typed
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = subscription.EventType });
        command.Parameters.Add(new NpgsqlParameter { Value = subscription.Consumer });
        command.Parameters.Add(new NpgsqlParameter { Value = cutover.HasValue ? CutoverBound(cutover.Value) : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        var set = new Dictionary<CatchUpBucket, long>();
        var all = new Dictionary<CatchUpBucket, long>();
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var count = reader.GetInt64(3);
                if (reader.GetString(0) == "t")
                {
                    totals[reader.GetString(2)] = count;
                    continue;
                }

                var bucket = Parse(reader.GetString(2));
                all[bucket] = all.GetValueOrDefault(bucket) + count;
                if (reader.GetBoolean(1))
                {
                    set[bucket] = set.GetValueOrDefault(bucket) + count;
                }
            }
        }

        var status = new CatchUpStatus(set, all, totals["set_workspaces"], totals["workspaces"]);

        // §5.4.7: the buckets are exclusive; a sum that differs from the independently counted total fails the status call.
        if (status.AllTotal != totals["all"] || status.SetTotal != totals["set"])
        {
            throw new InvalidOperationException("The catch-up bucket sums differ from the totals.");
        }

        return status;
    }

    /// <summary>
    /// RS-60: every workspace with a row of the subscribed type (in the set or not) after <paramref name="after"/>, ascending, at
    /// most <paramref name="limit"/> (uncapped paging). All of them are verified (owner review U01-R1): a workspace with no set
    /// row can still hold an unrecorded row whose publish died, which only the tenant check can see.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> WorkspacesAsync(CatchUpSubscription subscription, Guid after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return await ReadGuidsAsync("""
            SELECT DISTINCT workspace_id FROM messaging.outbox_messages
            WHERE event_type = $1 AND workspace_id > $2
            ORDER BY workspace_id LIMIT $3
            """, cancellationToken, subscription.EventType, after, limit).ConfigureAwait(false);
    }

    /// <summary>RS-63: the database time (the cutover instant is read with it at Worker start).</summary>
    public async Task<DateTimeOffset> DatabaseTimeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? reader.GetFieldValue<DateTimeOffset>(0)
            : throw new InvalidOperationException("The database returned no time.");
    }

    /// <summary>
    /// RS-64: the session advisory lock of one pass on a held scheduler connection, or null when another Worker holds it. The handle
    /// unlocks explicitly before the connection goes back to the pool: Npgsql resets a pooled connection lazily (on its next use),
    /// so merely closing it would leave the lock held by an idle pooled session.
    /// </summary>
    public async Task<PassLock?> TryLockPassAsync(CancellationToken cancellationToken)
    {
        var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1, 0)", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = PassLockNamespace });
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                return new PassLock(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>The held pass lock; disposing it unlocks (RS-68) and then releases the connection.</summary>
    public sealed class PassLock : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;

        internal PassLock(NpgsqlConnection connection) => _connection = connection;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1, 0)", _connection);
                unlock.Parameters.Add(new NpgsqlParameter { Value = PassLockNamespace });
                await unlock.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await _connection.DisposeAsync().ConfigureAwait(false); // a failed unlock leaves a broken session, which ends
            }
        }
    }

    /// <summary>
    /// The lower bound of the ids at or after <paramref name="cutover"/>: the smallest UUIDv7 of the millisecond after it (rounded
    /// up, so a row of the cutover's own millisecond counts as before it: the set only grows). UUIDs compare bytewise, and a
    /// UUIDv7 starts with its big-endian Unix milliseconds, so <c>id &lt; bound</c> holds exactly for v7 ids of earlier
    /// milliseconds. PostgreSQL 17's <c>uuid_extract_timestamp</c> reads version 1 only (v7 from 18), hence the bound. An id that
    /// is not v7 counts as in the set (conservative).
    /// </summary>
    public static Guid CutoverBound(DateTimeOffset cutover)
    {
        var milliseconds = cutover.ToUnixTimeMilliseconds() + 1;
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear(); // explicit: every byte but the timestamp, version and variant is zero, whatever SkipLocalsInit says
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(milliseconds & 0xFF);
            milliseconds >>= 8;
        }

        bytes[6] = 0x70; // version 7
        bytes[8] = 0x80; // RFC 9562 variant
        return new Guid(bytes, bigEndian: true);
    }

    private static CatchUpBucket Parse(string bucket) => bucket switch
    {
        "unpublished" => CatchUpBucket.Unpublished,
        "recorded" => CatchUpBucket.Recorded,
        "pending" => CatchUpBucket.Pending,
        "dead" => CatchUpBucket.Dead,
        "missing" => CatchUpBucket.Missing,
        _ => CatchUpBucket.Anomalous,
    };

    private async Task<IReadOnlyList<Guid>> ReadGuidsAsync(string sql, CancellationToken cancellationToken, params object[] values)
    {
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL defined in this class; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<bool> ReadBoolAsync(string sql, CancellationToken cancellationToken, params object[] values)
    {
        await using var connection = await dataSource.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA2100 // constant SQL defined in this class; values are bind parameters
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}

/// <summary>Creates the missing deliveries of one workspace for one subscribed consumer (U01 design §5.4 step 5). Returns the number created.</summary>
public sealed record ScheduleCatchUpCommand(Guid WorkspaceId, string Consumer) : ICommand<int>;

/// <summary>The tenant-scoped effect check of one workspace (U01 design §5.4.8 condition 2) for the set before <see cref="Cutover"/>.</summary>
public sealed record VerifyCatchUpQuery(Guid WorkspaceId, string Consumer, DateTimeOffset Cutover) : IQuery<CatchUpVerification>;

/// <param name="SetInbox">Inbox rows of the consumer whose message is in the set.</param>
/// <param name="SetWithoutEffect">Of those, how many have no effect row.</param>
/// <param name="EffectWithoutInbox">Effect rows with no inbox row of the consumer (any time).</param>
/// <param name="DeadPublishes">Unrecorded rows of the type (set or not) whose <c>outbox:{id}</c> publish job is terminal without success
/// (<c>dead</c> or <c>cancelled</c>; R-4; any one blocks completion).</param>
public sealed record CatchUpVerification(long SetInbox, long SetWithoutEffect, long EffectWithoutInbox, long DeadPublishes);

/// <summary>
/// The second System-actor authorizer (ADR-016 Amendment A1, U01 design §5.4 step 5): only the Worker's System actor, only for a
/// subscribed consumer, and only after re-verifying on the scheduler connection that the workspace has catch-up work (missing rows)
/// or rows to verify. That database-verified provenance is what lets it enter the workspace scope; anything else is 404.
/// </summary>
public sealed class CatchUpAuthorizer(CatchUpQueries queries, IEnumerable<CatchUpSubscription> subscriptions)
    : IRequestAuthorizer<ScheduleCatchUpCommand>, IRequestAuthorizer<VerifyCatchUpQuery>
{
    public async Task<AuthorizationDecision> AuthorizeAsync(ScheduleCatchUpCommand request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        if (request is null || !IsSystem(actor) || Subscription(request.Consumer) is not { } subscription || request.WorkspaceId == Guid.Empty)
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        return await queries.HasMissingAsync(request.WorkspaceId, subscription, cancellationToken).ConfigureAwait(false)
            ? AuthorizationDecision.AllowWorkspace(request.WorkspaceId)
            : AuthorizationDecision.Deny(Error.NotFound);
    }

    public async Task<AuthorizationDecision> AuthorizeAsync(VerifyCatchUpQuery request, ICurrentActor actor, CancellationToken cancellationToken)
    {
        if (request is null || !IsSystem(actor) || Subscription(request.Consumer) is not { } subscription || request.WorkspaceId == Guid.Empty)
        {
            return AuthorizationDecision.Deny(Error.NotFound);
        }

        return await queries.HasRowsAsync(request.WorkspaceId, subscription, cancellationToken).ConfigureAwait(false)
            ? AuthorizationDecision.AllowWorkspace(request.WorkspaceId)
            : AuthorizationDecision.Deny(Error.NotFound);
    }

    private static bool IsSystem(ICurrentActor actor) => WorkerSystemActor.Is(actor);

    private CatchUpSubscription? Subscription(string? consumer) =>
        subscriptions.FirstOrDefault(s => string.Equals(s.Consumer, consumer, StringComparison.Ordinal));
}

/// <summary>
/// <see cref="ScheduleCatchUpCommand"/> in the tenant unit of work as <c>docrelay_app</c> (U01 design §5.4 step 5): the per-workspace and
/// consumer transaction lock, up to 500 missing rows of this workspace (RLS), one job per row through <see cref="DeliveryJobs"/> with
/// <c>ON CONFLICT DO NOTHING RETURNING id</c>, and a dispatch pointer only for a job this call created. Reviewed statements RS-65 and RS-66.
/// </summary>
public sealed class ScheduleCatchUpHandler(MessagingDbContext messaging, IWorkspaceScope scope, IEnumerable<CatchUpSubscription> subscriptions,
    JobRuntimeOptions options, TimeProvider clock) : ICommandHandler<ScheduleCatchUpCommand, int>
{
    public const int Batch = 500;

    public async Task<Result<int>> HandleAsync(ScheduleCatchUpCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var workspaceId = scope.WorkspaceId ?? throw new InvalidOperationException("No workspace scope.");
        var subscription = subscriptions.First(s => string.Equals(s.Consumer, command.Consumer, StringComparison.Ordinal));
        return await messaging.ExecuteInTenantTransactionAsync(async ct =>
        {
            await messaging.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({CatchUpQueries.LockNamespace}, hashtext({workspaceId.ToString("D") + ":" + subscription.Consumer}))",
                ct).ConfigureAwait(false);
            var missing = await messaging.Database.SqlQuery<Guid>($"""
                SELECT o.id AS "Value" FROM messaging.outbox_messages o
                WHERE o.workspace_id = {workspaceId} AND o.event_type = {subscription.EventType} AND o.status = 'published'
                  AND NOT EXISTS (SELECT 1 FROM messaging.inbox_messages i
                                  WHERE i.workspace_id = o.workspace_id AND i.consumer = {subscription.Consumer} AND i.message_id = o.id)
                  AND NOT EXISTS (SELECT 1 FROM messaging.jobs j
                                  WHERE j.workspace_id = o.workspace_id
                                    AND j.idempotency_key = 'deliver:' || replace(o.id::text, '-', '') || ':' || {subscription.Consumer})
                ORDER BY o.id LIMIT {Batch}
                """).ToListAsync(ct).ConfigureAwait(false);
            var created = 0;
            foreach (var outboxId in missing)
            {
                var now = clock.GetUtcNow();
                var job = DeliveryJobs.For(Guid.CreateVersion7(now), workspaceId, outboxId, subscription.Consumer, now);
                var inserted = await messaging.Database.SqlQuery<Guid>($"""
                    INSERT INTO messaging.jobs (id, workspace_id, job_type, resource_id, idempotency_key, payload, status, attempt_fence, version, created_at)
                    VALUES ({job.Id}, {job.WorkspaceId}, {job.JobType}, {job.ResourceId}, {job.IdempotencyKey}, {job.Payload}::jsonb,
                            {job.Status}, {job.AttemptFence}, {job.Version}, {job.CreatedAt})
                    ON CONFLICT (workspace_id, idempotency_key) DO NOTHING
                    RETURNING id AS "Value"
                    """).ToListAsync(ct).ConfigureAwait(false);
                if (inserted.Count == 1)
                {
                    await Outbox.EnqueuePointerAsync(messaging, workspaceId, job.Id, options.MaxAttempts, now, ct).ConfigureAwait(false);
                    created++;
                }
            }

            return created;
        }, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// <see cref="VerifyCatchUpQuery"/> in tenant read transactions as <c>docrelay_app</c> (U01 design §5.4.8 condition 2):
/// compares the consumer's inbox message ids with the consumer module's effect source ids as sets, and counts the set's dead
/// publishes. Returns counts only. Reviewed statement RS-67.
/// </summary>
public sealed class VerifyCatchUpHandler(MessagingDbContext messaging, IEnumerable<CatchUpSubscription> subscriptions,
    IEnumerable<IConsumerEffectVerifier> verifiers) : IQueryHandler<VerifyCatchUpQuery, CatchUpVerification>
{
    public async Task<Result<CatchUpVerification>> HandleAsync(VerifyCatchUpQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var bound = CatchUpQueries.CutoverBound(query.Cutover);
        var subscription = subscriptions.First(s => string.Equals(s.Consumer, query.Consumer, StringComparison.Ordinal));
        var verifier = verifiers.FirstOrDefault(v => string.Equals(v.Consumer, query.Consumer, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("No effect verifier is registered for the subscribed consumer.");
        // Three reads in this order, each its own tenant read transaction. A delivery commits its inbox row and its effect row
        // atomically, so: every effect row read in (1) has its inbox row in (2), and every inbox row read in (2) has its effect
        // row in (3). Deliveries committed between the reads are therefore never miscounted in either direction: neither a
        // false completion nor a spurious failure, without a shared snapshot across the two modules' stores.
        var effectsBefore = await verifier.ReadSourceEventIdsAsync(cancellationToken).ConfigureAwait(false);
        var (inbox, deadPublishes) = await messaging.ExecuteInTenantTransactionAsync(async ct =>
        {
            var ids = await messaging.Database.SqlQuery<InboxMessage>($"""
                SELECT message_id AS "MessageId", (uuid_extract_version(message_id) IS DISTINCT FROM 7 OR message_id < {bound}) AS "InSet"
                FROM messaging.inbox_messages WHERE workspace_id = {query.WorkspaceId} AND consumer = {subscription.Consumer}
                """).ToListAsync(ct).ConfigureAwait(false);
            var dead = await messaging.Database.SqlQuery<long>($"""
                SELECT count(*) AS "Value" FROM messaging.outbox_messages o
                WHERE o.workspace_id = {query.WorkspaceId} AND o.event_type = {subscription.EventType}
                  AND EXISTS (SELECT 1 FROM messaging.jobs j
                              WHERE j.workspace_id = o.workspace_id
                                AND j.idempotency_key = 'outbox:' || replace(o.id::text, '-', '') AND j.status IN ('dead', 'cancelled'))
                  AND NOT EXISTS (SELECT 1 FROM messaging.inbox_messages i
                                  WHERE i.workspace_id = o.workspace_id AND i.consumer = {subscription.Consumer} AND i.message_id = o.id)
                """).SingleAsync(ct).ConfigureAwait(false);
            return (ids, dead);
        }, cancellationToken).ConfigureAwait(false);
        var effectsAfter = await verifier.ReadSourceEventIdsAsync(cancellationToken).ConfigureAwait(false);

        var inboxIds = inbox.Select(static m => m.MessageId).ToHashSet();
        var setInbox = inbox.Where(static m => m.InSet).ToList();
        return new CatchUpVerification(
            setInbox.Count,
            setInbox.Count(m => !effectsAfter.Contains(m.MessageId)),
            effectsBefore.Count(id => !inboxIds.Contains(id)),
            deadPublishes);
    }

    private sealed class InboxMessage
    {
        public Guid MessageId { get; set; }

        public bool InSet { get; set; }
    }
}

/// <summary>The summed tenant verification of one pass (every set workspace, uncapped).</summary>
/// <param name="AnyFailed">A workspace's verification was refused or failed (the pass cannot be complete).</param>
public sealed record CatchUpVerificationTotals(long WorkspacesVerified, bool AnyFailed, long SetInbox, long SetWithoutEffect, long EffectWithoutInbox,
    long DeadPublishes = 0);

/// <summary>
/// The completion verdict of one pass (U01 design §5.4.8 conditions 1, 2 and 4; condition 3, two stable passes, is the operator's
/// comparison of consecutive pass reports). A pure function of the pass's facts, so every condition is tested on its own.
/// </summary>
public static class CatchUpVerdict
{
    public static bool IsComplete(CatchUpStatus status, CatchUpVerificationTotals totals, DateTimeOffset passTime, DateTimeOffset cutover)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(totals);
        var recorded = status.Count(CatchUpBucket.Recorded, set: true);
        return passTime >= cutover + ConsumerCatchUp.SettleWindow // late commits are visible (see SettleWindow)
            && recorded == status.SetTotal // condition 1: every set row recorded, so no unpublished, pending, dead, missing or anomalous one
            && status.Count(CatchUpBucket.Missing, set: false) == 0 // condition 1, independently of the cutover (clock skew, R-2)
            && status.Count(CatchUpBucket.Anomalous, set: false) == 0
            && status.Count(CatchUpBucket.Dead, set: false) == 0 // no dead delivery anywhere, nor a dead publish (below): an operator
            && totals.DeadPublishes == 0 // cutover set too early cannot hide one outside the set (owner acceptance is explicit)
            && !totals.AnyFailed // condition 2: every set workspace verified (R-3) …
            && totals.WorkspacesVerified == status.Workspaces // every workspace with a row of the type (U01-R1), not only the set's
            && totals.SetInbox == recorded // … the tenant inbox agrees with the scheduler's metadata …
            && totals.SetWithoutEffect == 0 // … every set inbox row has its effect row …
            && totals.EffectWithoutInbox == 0; // … and no effect row lacks its inbox row
    }
}

/// <summary>The outcome of one pass: deliveries created, the status, and (with a cutover) the verification and the completion verdict.</summary>
/// <param name="PassTime">The database time read just before the status statement.</param>
public sealed record CatchUpPassReport(
    CatchUpSubscription Subscription, bool Ran, DateTimeOffset? PassTime, int WorkspacesScheduled, int DeliveriesCreated, CatchUpStatus? Status,
    long WorkspacesVerified, long SetWithoutEffect, long EffectWithoutInbox, long DeadPublishes, bool? Complete)
{
    /// <summary>Workspaces whose catch-up command failed in this pass (rolled back; rediscovered next pass).</summary>
    public int WorkspacesFailed { get; init; }

    /// <summary>A workspace's verification was refused or failed in this pass (never complete then).</summary>
    public bool VerificationFailed { get; init; }
}

/// <summary>
/// One catch-up pass per subscription (U01 design §5.4 steps 4–8): under the session lock (one Worker at a time), discover up to 500
/// workspaces with missing rows and schedule each in its own DI scope as the System actor; then the status; and, when the operator
/// supplies the cutover instant, the uncapped per-workspace verification and the completion verdict of this pass (conditions 1, 2 and
/// 4; condition 3, two stable passes, is the operator's comparison of consecutive pass reports).
/// </summary>
public sealed class ConsumerCatchUp(IServiceScopeFactory scopes, CatchUpQueries queries, IEnumerable<CatchUpSubscription> subscriptions,
    IntegrationEventRegistry registry)
{
    public const int DiscoveryLimit = 500;

    /// <summary>
    /// A pass can report completion only once its database time is at least this long after the cutover (late commits): a
    /// producer transaction that took its outbox id before <c>C</c> ends within the runtime role's pinned
    /// <c>transaction_timeout</c> (60 s) plus the commit wait (20 s), so by then every row of the set is committed and visible to
    /// the status statement. The margin above that also absorbs a producer clock skew of several minutes (the ids are C# UUIDv7).
    /// </summary>
    public static readonly TimeSpan SettleWindow = TimeSpan.FromMinutes(15);

    /// <summary>Workspaces per verification page (a test may lower it; verification pages through every set workspace).</summary>
    internal int VerificationPage { get; set; } = 500;

    /// <summary>Fails when a subscribed consumer is not registered in this host (U01 design §5.4 step 1 startup check).</summary>
    public void EnsureSubscriptionsRegistered()
    {
        foreach (var subscription in subscriptions)
        {
            if (registry.Consumer(subscription.EventType, subscription.Consumer) is null)
            {
                throw new InvalidOperationException("A catch-up subscription names a consumer that is not registered.");
            }
        }
    }

    public async Task<IReadOnlyList<CatchUpPassReport>> RunPassAsync(DateTimeOffset? cutover, CancellationToken cancellationToken)
    {
        cutover = cutover?.ToUniversalTime(); // Npgsql writes timestamptz from offset 0 only
        EnsureSubscriptionsRegistered();
        await using var held = await queries.TryLockPassAsync(cancellationToken).ConfigureAwait(false);
        var reports = new List<CatchUpPassReport>();
        foreach (var subscription in subscriptions)
        {
            if (held is null)
            {
                reports.Add(new CatchUpPassReport(subscription, false, null, 0, 0, null, 0, 0, 0, 0, null));
                continue;
            }

            var scheduled = 0;
            var created = 0;
            var failed = 0;
            foreach (var workspaceId in await queries.DiscoverAsync(subscription, DiscoveryLimit, cancellationToken).ConfigureAwait(false))
            {
                // A failed command rolls back on its own and is rediscovered by the next pass (§5.4.10); the others still run.
                var result = await TrySendAsync(new ScheduleCatchUpCommand(workspaceId, subscription.Consumer), cancellationToken).ConfigureAwait(false);
                if (result is { IsSuccess: true } done)
                {
                    scheduled++;
                    created += done.Value;
                }
                else
                {
                    failed++;
                }
            }

            var passTime = await queries.DatabaseTimeAsync(cancellationToken).ConfigureAwait(false);
            var status = await queries.StatusAsync(subscription, cutover, cancellationToken).ConfigureAwait(false);
            if (cutover is not { } instant)
            {
                reports.Add(new CatchUpPassReport(subscription, true, passTime, scheduled, created, status, 0, 0, 0, 0, null) { WorkspacesFailed = failed });
                continue;
            }

            long verified = 0, withoutEffect = 0, withoutInbox = 0, deadPublishes = 0, setInbox = 0;
            var after = Guid.Empty;
            var verificationFailed = false;
            while (true)
            {
                var page = await queries.WorkspacesAsync(subscription, after, VerificationPage, cancellationToken).ConfigureAwait(false);
                if (page.Count == 0)
                {
                    break;
                }

                foreach (var workspaceId in page)
                {
                    var result = await TryQueryAsync(new VerifyCatchUpQuery(workspaceId, subscription.Consumer, instant), cancellationToken)
                        .ConfigureAwait(false);
                    if (result is not { IsSuccess: true } done)
                    {
                        verificationFailed = true;
                        continue;
                    }

                    verified++;
                    setInbox += done.Value.SetInbox;
                    withoutEffect += done.Value.SetWithoutEffect;
                    withoutInbox += done.Value.EffectWithoutInbox;
                    deadPublishes += done.Value.DeadPublishes;
                }

                after = page[^1];
            }

            var complete = CatchUpVerdict.IsComplete(status, new CatchUpVerificationTotals(verified, verificationFailed, setInbox, withoutEffect, withoutInbox, deadPublishes),
                passTime, instant);
            reports.Add(new CatchUpPassReport(subscription, true, passTime, scheduled, created, status, verified, withoutEffect, withoutInbox, deadPublishes, complete)
            {
                WorkspacesFailed = failed,
                VerificationFailed = verificationFailed,
            });
        }

        return reports;
    }

    private async Task<Result<TResult>?> TrySendAsync<TResult>(ICommand<TResult> command, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync(command, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // one workspace's failure must not stop the pass; it is counted, never logged with identifiers
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private async Task<Result<TResult>?> TryQueryAsync<TResult>(IQuery<TResult> query, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryAsync(query, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // one workspace's failure must not stop the pass; it is counted, never logged with identifiers
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private async Task<Result<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(command, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<Result<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            return await scope.ServiceProvider.GetRequiredService<IDispatcher>().QueryAsync(query, cancellationToken).ConfigureAwait(false);
        }
    }
}
