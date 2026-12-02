using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using Npgsql;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// Regression tests for test-context isolation (evidence: docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md).
/// Every test here uses its OWN isolated databases, so it can never disturb another test.
/// <para>Two contexts on the one shared fixture database can lease each other's pointers, because the claim is global
/// (ADR-016): the first test below, written against that wiring, failed deterministically (5 of 5 runs) with
/// "Sequence contains no matching element". The messaging classes run sequentially in one xUnit collection, so this
/// was not the cause of the historical failures (that was clock skew; see DatabaseClockAlignmentTests); it guards
/// against any test, in any collection, leaving claimable pointers behind. Each messaging test now gets an
/// <see cref="IsolatedDatabase"/>, which this test uses.</para>
/// </summary>
public sealed class TestContextIsolationTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Makes a just-queued pointer eligible now, explicitly. available_at is written from the application
    /// clock and compared with the database clock; the harness aligns the two (DatabaseAlignedClock), and this barrier
    /// keeps the interleaving below independent of that measurement. Test-fixture manipulation, like
    /// ExpireLeasesAsync.</summary>
    private static Task MakeEligibleAsync(MessagingHarness h, Guid workspace) =>
        h.AdminExecAsync("UPDATE messaging.dispatch_queue SET available_at = now() - interval '1 second' WHERE workspace_hint_id = $1", workspace);

    [Fact]
    public async Task Separate_test_contexts_never_claim_each_others_pointers()
    {
        await using var dbA = await IsolatedDatabase.CreateAsync(fixture, "isoA");
        await using var dbB = await IsolatedDatabase.CreateAsync(fixture, "isoB");
        await using var a = MessagingHarness.Create(dbA);
        await using var b = MessagingHarness.Create(dbB);
        var wa = Guid.CreateVersion7();
        await a.SeedWorkspaceAsync(wa);
        await b.SeedWorkspaceAsync(Guid.CreateVersion7());

        // Deterministic interleaving (no sleeps): A queues and its pointer becomes eligible, then B runs the same
        // global claim its helpers use, then A claims its own pointer with the exact helper expression.
        Assert.True((await a.CreateParentAsync(wa, "iso-a", "k-iso-a-" + Guid.NewGuid().ToString("N"))).IsSuccess);
        await MakeEligibleAsync(a, wa);
        var claimedByB = await b.Queue.ClaimEligibleAsync(Ct);
        var ownByA = (await a.Queue.ClaimEligibleAsync(Ct)).Single(p => p.WorkspaceHintId == wa);

        Assert.DoesNotContain(claimedByB, p => p.WorkspaceHintId == wa);
        Assert.Equal(1, ownByA.Attempt); // never pre-claimed by another context
    }

    [Fact]
    public async Task Within_one_database_the_dispatch_queue_claim_stays_global_as_ADR_016_requires()
    {
        // The fix isolates TEST contexts only. The production claim must still lease eligible pointers of every
        // workspace; a test-motivated tenant filter in the queue would fail here.
        await using var shared = await IsolatedDatabase.CreateAsync(fixture, "isoShared");
        await using var a = MessagingHarness.Create(shared);
        await using var b = MessagingHarness.Create(shared);
        var wa = Guid.CreateVersion7();
        await a.SeedWorkspaceAsync(wa);
        await b.SeedWorkspaceAsync(Guid.CreateVersion7());
        Assert.True((await a.CreateParentAsync(wa, "global", "k-global-" + Guid.NewGuid().ToString("N"))).IsSuccess);
        await MakeEligibleAsync(a, wa);

        var claimedByB = await b.Queue.ClaimEligibleAsync(Ct);

        Assert.Contains(claimedByB, p => p.WorkspaceHintId == wa);
    }

    [Fact]
    public async Task An_isolated_database_has_the_production_role_layout_and_is_dropped_afterwards()
    {
        string name;
        await using (var isolated = await IsolatedDatabase.CreateAsync(fixture, "isoLayout"))
        {
            name = isolated.Name;
            await using var admin = new NpgsqlConnection(isolated.AdminConnectionString);
            await admin.OpenAsync(Ct);
            await using var check = new NpgsqlCommand("""
                SELECT has_database_privilege($1, current_database(), 'CONNECT'),
                       has_database_privilege($1, current_database(), 'CREATE') OR has_database_privilege($1, current_database(), 'TEMP'),
                       has_database_privilege($2, current_database(), 'CONNECT'),
                       has_database_privilege($2, current_database(), 'CREATE') OR has_database_privilege($2, current_database(), 'TEMP'),
                       has_database_privilege($3, current_database(), 'CREATE'),
                       (SELECT count(*) FROM pg_catalog.pg_namespace WHERE nspname IN ('messaging', 'workspace', 'tenancy_probe'))
                """, admin);
            check.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Runtime });
            check.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Scheduler });
            check.Parameters.Add(new NpgsqlParameter { Value = DatabaseRoles.Migrator });
            await using var reader = await check.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal((true, false, true, false, true, 3L),
                (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetInt64(5)));

            // The runtime role really connects to it (same credentials as the fixture).
            await using var runtime = new NpgsqlConnection(isolated.RuntimeConnectionString);
            await runtime.OpenAsync(Ct);
        }

        await using var server = new NpgsqlConnection(fixture.AdminConnectionString);
        await server.OpenAsync(Ct);
        await using var exists = new NpgsqlCommand("SELECT count(*) FROM pg_catalog.pg_database WHERE datname = $1", server);
        exists.Parameters.Add(new NpgsqlParameter { Value = name });
        Assert.Equal(0L, (long)(await exists.ExecuteScalarAsync(Ct))!);
    }
}
