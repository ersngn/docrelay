using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Messaging;
using DocRelay.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Database;

/// <summary>T30 (N01 design §10): the queue lane migration on a database that already holds queued and running pointers.</summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class MessagingJobLanesMigrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Previous = "20261221134432_MessagingCatchUpAccess";

    private readonly Guid _workspace = Guid.CreateVersion7();
    private IsolatedDatabase db = null!;
    private MessagingHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(MessagingJobLanesMigrationTests));
        _h = MessagingHarness.Create(db);
        await _h.SeedWorkspaceAsync(_workspace);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_h, db);

    private async Task MigrateAsync(string? target)
    {
        await using var context = MigrationRunner.Modules.Single(static m => m.Module == "Messaging").CreateContext(db.MigratorConnectionString);
        await context.GetService<IMigrator>().MigrateAsync(target, cancellationToken: Ct);
    }

    private Task<Guid> InsertAsync(string columns, string values) => _h.AdminGuidAsync($"""
        WITH job AS (
          INSERT INTO messaging.jobs (id, workspace_id, job_type, resource_id, idempotency_key)
          VALUES ('{Guid.CreateVersion7()}', '{_workspace}', 'probe.any', gen_random_uuid(), gen_random_uuid()::text) RETURNING id, workspace_id)
        INSERT INTO messaging.dispatch_queue (id, workspace_hint_id, job_id{columns})
        SELECT '{Guid.CreateVersion7()}', workspace_id, id{values} FROM job RETURNING job_id
        """);

    [Fact]
    public async Task T30_existing_and_unnamed_pointers_stay_in_the_default_lane_and_are_claimed()
    {
        await MigrateAsync(Previous);
        var queued = await InsertAsync("", "");
        var running = await InsertAsync(", status, lease_token, lease_until, attempt_count", ", 'running', gen_random_uuid(), now() - interval '1 second', 1");

        await MigrateAsync(null);
        var later = await InsertAsync("", ""); // a writer that does not name the lane

        Assert.Equal(3L, await _h.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE lane = 'default'"));
        Assert.Empty(await _h.Queue.ClaimEligibleAsync(10, JobLane.Email, Ct));
        Assert.Equal(new HashSet<Guid> { queued, running, later }, (await _h.Queue.ClaimEligibleAsync(10, JobLane.Default, Ct)).Select(p => p.JobId).ToHashSet());
    }

    /// <summary>The owner has no policy on the queue and row security is forced for it too: the check must see the rows all the same.</summary>
    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    public async Task The_rollback_refuses_while_an_email_pointer_is_open_and_restores_the_previous_state_otherwise(string status)
    {
        var lease = status == "running";
        var job = await InsertAsync(", lane, status" + (lease ? ", lease_token, lease_until, attempt_count" : ""),
            $", 'email', '{status}'" + (lease ? ", gen_random_uuid(), now(), 1" : ""));

        var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(Previous));
        Assert.Equal("23001", refused.SqlState);
        Assert.Equal((1L, 1L), (await _h.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE lane = 'email'"),
            await _h.AdminScalarAsync("SELECT count(*) FROM pg_class WHERE oid = 'messaging.dispatch_queue'::regclass AND relforcerowsecurity")));

        await _h.AdminExecAsync("UPDATE messaging.dispatch_queue SET status = 'dead', lease_token = NULL, lease_until = NULL WHERE job_id = $1", job);
        await MigrateAsync(Previous);
        Assert.Equal((0L, 1L), (await _h.AdminScalarAsync("SELECT count(*) FROM information_schema.columns WHERE table_schema = 'messaging' AND column_name = 'lane'"),
            await _h.AdminScalarAsync("SELECT count(*) FROM pg_class WHERE oid = 'messaging.dispatch_queue'::regclass AND relrowsecurity AND relforcerowsecurity")));

        await MigrateAsync(null);
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var transaction = await admin.BeginTransactionAsync(Ct);
        // PostgreSQL never reuses the position of a dropped column: after a rollback and a new upgrade the lane is column 12, not 11.
        // Everything else about the column, and every other catalog fact, must be as reviewed.
        var violations = (await CatalogInvariants.FindViolationsAsync(admin, transaction)).Where(v => v.StartsWith("messaging", StringComparison.Ordinal))
            .Select(v => v.Replace("dispatch_queue|12|lane|", "dispatch_queue|11|lane|", StringComparison.Ordinal)).ToList();
        var lane = violations.Where(v => v.Contains("dispatch_queue|11|lane|", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lane.Count);
        Assert.Single(lane.Select(v => v[v.IndexOf('[', StringComparison.Ordinal)..]).Distinct()); // found and expected differ in the position only
        violations.RemoveAll(lane.Contains);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }
}
