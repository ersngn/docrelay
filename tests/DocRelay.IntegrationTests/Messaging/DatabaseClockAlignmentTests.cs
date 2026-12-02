using DocRelay.IntegrationTests.Database;

namespace DocRelay.IntegrationTests.Messaging;

/// <summary>
/// Regression tests for the clock mechanism behind the historical messaging failures
/// (docs/evidence/D01-TEST-INFRASTRUCTURE-RELIABILITY.md). A queued pointer's available_at is written from the
/// application clock, but eligibility is decided by the database clock. When the database (Docker VM) clock runs
/// behind the test host, a just-queued pointer is not yet claimable, and the helpers failed with
/// "Sequence contains no matching element". The production comparison is unchanged; the test harness's application
/// clock is aligned to the database clock instead.
/// </summary>
public sealed class DatabaseClockAlignmentTests(PostgresFixture fixture)
{
    /// <summary>Simulates a test host whose clock runs ahead of the database server clock.</summary>
    private sealed class AheadClock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + ahead;
    }

    [Fact]
    public async Task A_host_clock_ahead_of_the_database_does_not_hide_a_just_queued_pointer()
    {
        await using var db = await IsolatedDatabase.CreateAsync(fixture, "clockAhead");
        await using var h = MessagingHarness.Create(db, hostClock: new AheadClock(TimeSpan.FromSeconds(2)));
        var workspace = Guid.CreateVersion7();
        await h.SeedWorkspaceAsync(workspace);

        // Claims the just-queued publish pointer (outbox path), then the just-queued delivery pointer (job path).
        var (_, delivery) = await h.ParentWithQueuedDeliveryAsync(workspace);

        Assert.Equal(1, (await h.ClaimAsync(delivery)).Attempt);
    }

    [Fact]
    public async Task A_clock_difference_beyond_the_tested_bound_fails_with_a_clear_diagnostic()
    {
        await using var db = await IsolatedDatabase.CreateAsync(fixture, "clockBound");

        var error = Assert.Throws<InvalidOperationException>(() => MessagingHarness.Create(db, hostClock: new AheadClock(TimeSpan.FromSeconds(30))));

        Assert.Contains("database clock", error.Message, StringComparison.Ordinal);
    }
}
