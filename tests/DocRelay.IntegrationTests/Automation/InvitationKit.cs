using DocRelay.Automation.Contracts;
using DocRelay.Automation.Infrastructure;
using DocRelay.Automation.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Application.Cqrs;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Tenancy;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Email;
using DocRelay.IntegrationTests.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>A queued invitation, its two jobs and the request behind it.</summary>
internal sealed record QueuedInvitation(Guid Id, Guid SendJob, Guid ExpiryJob, InvitationRequest Request);

/// <summary>
/// The real Automation module on both host graphs of a <see cref="MessagingHarness"/> (N01): the API side queues and encrypts, the Worker side runs the real jobs, each registered by
/// the hosts' own extension methods, on real PostgreSQL with the real roles. The email sender is a recording double unless a test asks for SMTP. Every log event of both graphs is
/// captured at Trace. All data is synthetic.
/// </summary>
internal sealed class InvitationKit : IAsyncDisposable
{
    public const string Token = "SENTINEL-token_0123456789abcdefghijklmnopqrstuvwxyz";
    public const string Recipient = "sentinel.person@example.test";
    public const string Business = "Sentinel Studio";
    public const string Origin = "https://portal.example.test";

    private const long CommitLock = 747474;

    private readonly IDatabaseEndpoints _db;
    private readonly DirectoryInfo? _ownedKeys;

    private InvitationKit(IDatabaseEndpoints db, MessagingHarness harness, RecordingSender sender, EventCapture logs, CommandCapture commands, string keys, DirectoryInfo? ownedKeys, Guid workspace)
    {
        _db = db;
        H = harness;
        Sender = sender;
        Logs = logs;
        Commands = commands;
        Keys = keys;
        _ownedKeys = ownedKeys;
        Workspace = workspace;
    }

    public MessagingHarness H { get; }

    public RecordingSender Sender { get; }

    public EventCapture Logs { get; }

    /// <summary>Every statement the module's own context sent, on both graphs.</summary>
    public CommandCapture Commands { get; }

    public string Keys { get; }

    public Guid Workspace { get; }

    public JobLaneRunner Runner => H.Worker.GetRequiredKeyedService<JobLaneRunner>(JobLane.Email);

    /// <param name="db">The isolated database.</param>
    /// <param name="shareWith">Another Worker process of the same deployment: the same workspace and key ring.</param>
    /// <param name="outcome">What the recording sender answers; accepted by default.</param>
    /// <param name="smtpPort">Uses the real SMTP sender against this loopback port instead of the recording one.</param>
    /// <param name="settings">Worker settings that replace the working defaults; a null value removes one.</param>
    /// <param name="options">Runtime options; the recording's retries never wait here.</param>
    /// <param name="runtime">Changes the runtime connection string (a fault relay).</param>
    /// <param name="leases">Scripted lease checks.</param>
    /// <param name="configureWorker">Runs after the Worker's composition.</param>
    /// <param name="laneOptions">Backpressure values.</param>
    public static async Task<InvitationKit> CreateAsync(IDatabaseEndpoints db, InvitationKit? shareWith = null, Func<EmailMessage, int, SendOutcome>? outcome = null, int? smtpPort = null,
        Dictionary<string, string?>? settings = null, JobRuntimeOptions? options = null, Action<NpgsqlConnectionStringBuilder>? runtime = null, ScriptedLeases? leases = null,
        Action<IServiceCollection>? configureWorker = null, JobLaneOptions? laneOptions = null)
    {
        var ownedKeys = shareWith is null ? Directory.CreateTempSubdirectory("docrelay-automation-keys-") : null;
        var keys = shareWith?.Keys ?? ownedKeys!.FullName;
        var sender = new RecordingSender(outcome);
        var logs = new EventCapture();
        var commands = new CommandCapture();
        options ??= new JobRuntimeOptions();
        options.RecordingRetryDelays = [TimeSpan.Zero, TimeSpan.Zero];
        var api = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Automation:NotificationProtection:KeyDirectory"] = keys,
            ["Automation:NotificationProtection:GenerateKeys"] = "true",
        }).Build();
        var worker = new ConfigurationBuilder().AddInMemoryCollection(WorkerSettings(keys, smtpPort ?? 9).Where(s => settings?.ContainsKey(s.Key) != true).Concat(settings ?? [])).Build();
        var harness = MessagingHarness.Create(db, options: options, runtime: runtime, leases: leases,
            configure: services =>
            {
                services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
                new AutomationModule().AddServices(services, api);
                services.ConfigureDbContext<AutomationDbContext>(o => o.AddInterceptors(commands));
            },
            configureApi: services => services.AddInvitationNotifications(api),
            configureWorker: services =>
            {
                services.AddSingleton<IConfigurationRoot>(worker);
                services.AddInvitationDelivery(worker, "Testing");
                if (smtpPort is null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IEmailSender>(sender));
                }

                if (laneOptions is not null)
                {
                    services.AddSingleton(laneOptions);
                }

                configureWorker?.Invoke(services);
            });
        harness.Worker.GetRequiredService<JobTypeRegistry>().EnsureWorkerReady();
        var workspace = shareWith?.Workspace ?? Guid.CreateVersion7();
        await harness.SeedWorkspaceAsync(workspace);
        return new InvitationKit(db, harness, sender, logs, commands, keys, ownedKeys, workspace);
    }

    public static Dictionary<string, string?> WorkerSettings(string keys, int smtpPort) => new()
    {
        ["Automation:EmailDelivery:Enabled"] = "true",
        ["Automation:EmailDelivery:RecipientOrigin"] = Origin,
        ["Automation:NotificationProtection:KeyDirectory"] = keys,
        ["Email:Smtp:Host"] = "127.0.0.1",
        ["Email:Smtp:Port"] = smtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Email:Smtp:Security"] = "None",
        ["Email:Smtp:AllowUnencryptedLoopback"] = "true",
        ["Email:Smtp:FromAddress"] = "no-reply@docrelay.example.test",
        ["Email:Smtp:MessageIdDomain"] = "docrelay.example.test",
        ["Email:Smtp:TimeoutSeconds"] = "2",
    };

    // ---------- the caller's side ----------

    public static InvitationRequest Request(string locale = "en") => new(Guid.CreateVersion7(), 1, new InvitationSecret(Token), DateTimeOffset.UtcNow.AddDays(14), Recipient, locale, Business,
        new DateTimeOffset(2027, 1, 15, 17, 0, 0, TimeSpan.FromHours(3)), "Europe/Istanbul");

    /// <summary>Runs work in one tenant unit of work of the API graph, as K02's command will.</summary>
    public async Task<T> InWorkspaceAsync<T>(Func<IServiceProvider, CancellationToken, Task<TransactionOutcome<T>>> work, Guid? workspace = null)
    {
        await using var scope = H.Api.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<WorkspaceScope>().Enter(workspace ?? Workspace);
        return await scope.ServiceProvider.GetRequiredService<ITenantUnitOfWork>().ExecuteAsync(ct => work(scope.ServiceProvider, ct), Ct);
    }

    public Task<InvitationQueueResult> TryQueueAsync(InvitationRequest request, Guid? workspace = null) =>
        InWorkspaceAsync(async (services, ct) => TransactionOutcome.Commit(await services.GetRequiredService<IInvitationNotifications>().QueueAsync(request, ct)), workspace);

    public async Task<QueuedInvitation> QueueAsync(InvitationRequest? request = null, Guid? workspace = null)
    {
        request ??= Request();
        var result = await TryQueueAsync(request, workspace);
        Assert.Equal(InvitationQueueStatus.Queued, result.Status);
        return new QueuedInvitation(result.NotificationId!.Value, await JobOfAsync(result.NotificationId.Value, "automation.send_invitation"),
            await JobOfAsync(result.NotificationId.Value, "automation.expire_notification"), request);
    }

    private Task<Guid> JobOfAsync(Guid notification, string type) =>
        H.AdminGuidAsync("SELECT id FROM messaging.jobs WHERE resource_id = $1 AND job_type = $2", notification, type);

    // ---------- the Worker's side ----------

    public Task<JobStepReport?> RunEmailAsync(CancellationToken? token = null) => H.Orchestrator.RunNextAsync(JobLane.Email, token ?? Ct);

    /// <summary>The default lane and the exhausted jobs of every lane.</summary>
    public Task<JobCycleReport> RunDefaultAsync() => H.Orchestrator.RunOnceAsync(Ct);

    public async Task<ClaimedPointer> ClaimEmailAsync() => Assert.Single(await H.Queue.ClaimEligibleAsync(1, JobLane.Email, Ct));

    /// <summary>A job waiting for its backoff becomes due.</summary>
    public Task MakeDueAsync(Guid job) =>
        H.AdminExecAsync("UPDATE messaging.dispatch_queue SET available_at = now() - interval '1 second' WHERE job_id = $1 AND status = 'queued'", job);

    public Task ExpireLeasesAsync() => H.ExpireLeasesAsync(Workspace);

    /// <summary>Time passes for one pointer: what is left of its lease and due time is what the runtime wrote, minus this.</summary>
    public Task ElapseAsync(Guid job, TimeSpan by) =>
        H.AdminExecAsync("UPDATE messaging.dispatch_queue SET lease_until = lease_until - $2, available_at = available_at - $2 WHERE job_id = $1", job, by);

    /// <summary>The pointer's attempts are used up and its lease is over: the default loop finalizes the job.</summary>
    public Task ExhaustAsync(Guid job) => H.AdminExecAsync("""
        UPDATE messaging.dispatch_queue SET status = 'running', attempt_count = max_attempts, lease_token = coalesce(lease_token, gen_random_uuid()), lease_until = now() - interval '1 second'
        WHERE job_id = $1
        """, job);

    // ---------- what is stored ----------

    /// <summary>State, reason, payload, sent time, then the attempts in order: <c>failed/smtp_4xx erased [1:failed/smtp_4xx]</c>.</summary>
    public async Task<string> NotificationAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(_db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("""
            SELECT n.status || '/' || coalesce(n.last_error_code, '-') || CASE WHEN n.protected_payload IS NULL THEN ' erased' ELSE ' payload' END
                || CASE WHEN n.sent_at IS NULL THEN '' ELSE ' sent' END
                || coalesce((SELECT ' [' || string_agg(a.attempt_no || ':' || a.status || coalesce('/' || a.error_code, ''), ', ' ORDER BY a.attempt_no) || ']'
                             FROM automation.delivery_attempts a WHERE a.notification_id = n.id), '')
            FROM automation.notifications n WHERE n.id = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Job status and code, then the pointer's status and attempts.</summary>
    public async Task<string> JobAsync(Guid job)
    {
        var state = await H.JobStateAsync(job);
        var attempts = await H.AdminScalarAsync("SELECT attempt_count FROM messaging.dispatch_queue WHERE job_id = $1", job);
        return $"{state.Status}/{state.Code ?? "-"} pointer {await H.PointerStatusAsync(job)} after {attempts}";
    }

    public Task<long> RowsAsync(string table) => H.AdminScalarAsync($"SELECT count(*) FROM {table}");

    // ---------- faults ----------

    /// <summary>Holds every COMMIT that wrote a row of an automation <paramref name="table"/> (<paramref name="operation"/> INSERT or UPDATE) on an advisory lock.</summary>
    public async Task InstallCommitHoldAsync(string operation, string table)
    {
        await H.AdminExecAsync($"""
            CREATE FUNCTION tenancy_probe.automation_hook() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              PERFORM pg_advisory_lock({CommitLock});
              PERFORM pg_advisory_unlock({CommitLock});
              RETURN NULL;
            END $$;
            """);
        await H.AdminExecAsync($"""
            CREATE CONSTRAINT TRIGGER automation_hook AFTER {operation} ON automation.{table}
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION tenancy_probe.automation_hook();
            """);
    }

    public Task<Task<T>> DuringCommitAsync<T>(Func<Task<T>> operation, Func<NpgsqlConnection, Task> whileHeld) =>
        CommitHold.RunAsync(_db.AdminConnectionString, CommitLock, "docrelay_app", operation, (_, admin) => whileHeld(admin), Ct);

    /// <summary>Every UPDATE of an automation <paramref name="table"/> fails until <see cref="AllowUpdatesAsync"/>: a recording that cannot be written.</summary>
    public async Task RefuseUpdatesAsync(string table)
    {
        await H.AdminExecAsync("""
            CREATE OR REPLACE FUNCTION tenancy_probe.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused by the test'; END $$;
            """);
        await H.AdminExecAsync($"CREATE TRIGGER refuse BEFORE UPDATE ON automation.{table} FOR EACH ROW EXECUTE FUNCTION tenancy_probe.refuse();");
    }

    public Task AllowUpdatesAsync(string table) => H.AdminExecAsync($"DROP TRIGGER refuse ON automation.{table};");

    /// <summary>Waits for an observed database state, never a fixed time.</summary>
    public async Task UntilAsync(string sql, string what, params object[] values)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await H.AdminScalarAsync(sql, values) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, $"never observed: {what}");
            await Task.Delay(20, Ct);
        }
    }

    // ---------- INV-5 ----------

    /// <summary>No secret, address, name, link or body in any log event of either graph, at any level. Every kit checks this again when it closes, so it holds after every scenario.</summary>
    public void AssertNothingLeaked()
    {
        Assert.NotEmpty(Logs.Events); // otherwise the assertion would prove nothing
        AssertNoSentinel();
    }

    private void AssertNoSentinel()
    {
        foreach (var sentinel in new[] { Token, "sentinel.person", Business, "/r/", "Sentinel" })
        {
            Assert.DoesNotContain(Logs.Lines, l => l.Contains(sentinel, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(Logs.Events, e => e.Fields.Values.Any(v => v.Contains(sentinel, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await H.DisposeAsync();
        _ownedKeys?.Delete(recursive: true);
        AssertNoSentinel();
    }
}
