using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>
/// The end of a payload's lifetime (N01 design §4.4, INV-4; matrix T32, T37, T38): the default lane ends what is still open and erases the secret, without a key or a provider, and in
/// any order with a send that is being recorded. The 72 hours hold while the Worker runs and its expiry succeeds; nothing here says more.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class InvitationExpiryTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string MarkerOpen = "SELECT count(*) FROM automation.delivery_attempts WHERE notification_id = $1 AND status = 'sending'";

    /// <summary>A Worker backend that waits for the notification's row lock.</summary>
    private const string WaitsForNotification = """
        SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_app' AND state = 'active' AND wait_event_type = 'Lock'
          AND query ILIKE '%automation.notifications%FOR UPDATE%'
        """;

    private IsolatedDatabase db = null!;
    private InvitationKit _k = null!;
    private SendOutcome _answer = SendOutcome.Accepted;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(InvitationExpiryTests));
        _k = await InvitationKit.CreateAsync(db, outcome: (_, _) => _answer);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    private Task ReachExpiryAsync(QueuedInvitation queued) => _k.ElapseAsync(queued.ExpiryJob, TimeSpan.FromHours(73));

    private static SendOutcome OutcomeOf(string name) => name switch
    {
        "accepted" => SendOutcome.Accepted,
        "deferred" => SendOutcome.Transient("smtp_4xx", definitelyNotAccepted: true),
        _ => SendOutcome.Transient("submission_interrupted"),
    };

    [Fact]
    public async Task The_expiry_is_claimed_at_its_time_and_not_before()
    {
        var queued = await _k.QueueAsync();
        await _k.ElapseAsync(queued.ExpiryJob, TimeSpan.FromHours(71.9));

        Assert.Equal(0, (await _k.RunDefaultAsync()).Claimed);
        Assert.Equal("queued/- payload", await _k.NotificationAsync(queued.Id));

        await _k.ElapseAsync(queued.ExpiryJob, TimeSpan.FromHours(0.2));
        Assert.Equal(1, (await _k.RunDefaultAsync()).Succeeded);
        Assert.Equal("failed/expired erased", await _k.NotificationAsync(queued.Id));
    }

    /// <summary>A known limit (evidence §14.9): when the Worker cannot even start the job, because its tenant login fails, no backoff applies. The twenty claims are then used up after about forty
    /// minutes of two-minute leases, and the secret stays although the login works again. It is not silent: the dead job is reported.</summary>
    [Fact]
    public async Task An_expiry_that_can_never_start_ends_dead_keeps_the_secret_and_is_reported()
    {
        var queued = await _k.QueueAsync();
        await ReachExpiryAsync(queued);
        await using var broken = await InvitationKit.CreateAsync(db, shareWith: _k, runtime: static csb =>
        {
            csb.Host = "127.0.0.1";
            csb.Port = 1;
        });
        for (var claim = 1; claim <= 20; claim++)
        {
            var report = await broken.RunDefaultAsync();
            Assert.Equal((1, 1), (report.Claimed, report.Abandoned));
            await _k.ExpireLeasesAsync();
        }

        Assert.Equal(1, (await _k.RunDefaultAsync()).DeadLettered);

        Assert.Equal("dead/attempts_exhausted pointer dead after 20", await _k.JobAsync(queued.ExpiryJob));
        Assert.Equal("queued/- payload", await _k.NotificationAsync(queued.Id));
        Assert.Equal("automation.expire_notification", Assert.Single(_k.Logs.Of(46012)).Fields["JobType"]);
    }

    /// <summary>T32, F15: the email lane never opens again. A waiting invitation expires, one whose send was never recorded becomes unknown with its attempt, a sent one stays as it is.</summary>
    [Fact]
    public async Task T32_waiting_and_stuck_invitations_end_and_lose_their_secret_while_the_lane_is_closed()
    {
        var sent = await _k.QueueAsync();
        await _k.RunEmailAsync();
        var stuck = await _k.QueueAsync();
        await _k.RefuseUpdatesAsync("delivery_attempts");
        Assert.Equal(JobStepOutcome.Abandoned, (await _k.RunEmailAsync())!.Outcome);
        await _k.AllowUpdatesAsync("delivery_attempts");
        var waiting = await _k.QueueAsync();
        await using var closed = await InvitationKit.CreateAsync(db, shareWith: _k, settings: new() { ["Automation:EmailDelivery:Enabled"] = null, ["Automation:NotificationProtection:KeyDirectory"] = null });
        foreach (var queued in new[] { sent, stuck, waiting })
        {
            await ReachExpiryAsync(queued);
        }

        Assert.Equal(3, (await closed.RunDefaultAsync()).Succeeded);

        Assert.Equal("sent/- erased sent [1:sent]", await _k.NotificationAsync(sent.Id));
        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(stuck.Id));
        Assert.Equal("failed/expired erased", await _k.NotificationAsync(waiting.Id));
        Assert.Equal(0L, await _k.H.AdminScalarAsync("SELECT count(*) FROM automation.notifications WHERE protected_payload IS NOT NULL"));
        Assert.Empty(closed.Sender.Sent);
    }

    /// <summary>T38, F23: the Worker that sends is stalled past the expiry. Its acceptance comes too late: it is dropped, reported once, and nothing is sent again.</summary>
    [Fact]
    public async Task T38_an_acceptance_after_the_expiry_is_dropped_and_reported()
    {
        _k.Sender.Gate = new TaskCompletionSource();
        var queued = await _k.QueueAsync();
        var sending = _k.RunEmailAsync();
        await _k.UntilAsync(MarkerOpen, "the marker", queued.Id);
        await ReachExpiryAsync(queued);
        Assert.Equal(1, (await _k.RunDefaultAsync()).Succeeded);
        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));

        _k.Sender.Gate.SetResult();
        Assert.Equal(JobStepOutcome.Dead, (await sending)!.Outcome);

        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await _k.JobAsync(queued.SendJob));
        Assert.Single(_k.Logs.Of(46005));
        Assert.Null(await _k.RunEmailAsync());
        Assert.Single(_k.Sender.Sent);
    }

    /// <summary>
    /// T37, the recording first: its transaction holds the notification and is still inside COMMIT when the expiry comes. The expiry waits, then decides from what was recorded.
    /// </summary>
    [Theory]
    [InlineData("accepted", "sent/- erased sent [1:sent]", "succeeded/- pointer succeeded after 1")]
    [InlineData("unknown", "failed/outcome_unknown erased [1:failed/outcome_unknown]", "dead/outcome_unknown pointer dead after 1")]
    [InlineData("deferred", "failed/expired erased [1:failed/smtp_4xx]", "dead/expired pointer dead after 2")]
    public async Task T37_an_expiry_that_meets_a_recording_waits_for_it_and_agrees_with_it(string outcome, string notification, string job)
    {
        _answer = OutcomeOf(outcome);
        await _k.InstallCommitHoldAsync("UPDATE", "delivery_attempts");
        var queued = await _k.QueueAsync();
        await ReachExpiryAsync(queued);
        Task<JobCycleReport>? expiring = null;

        var recording = await _k.DuringCommitAsync(() => _k.RunEmailAsync(), async _ =>
        {
            expiring = Task.Run(_k.RunDefaultAsync, Ct);
            await _k.UntilAsync(WaitsForNotification, "the expiry waiting for the recording");
        });
        await recording;
        Assert.Equal(1, (await expiring!).Succeeded);
        await _k.MakeDueAsync(queued.SendJob);
        await _k.RunEmailAsync(); // the retry of a deferred one finds it expired

        Assert.Equal((notification, job), (await _k.NotificationAsync(queued.Id), await _k.JobAsync(queued.SendJob)));
        Assert.Single(_k.Sender.Sent);
    }

    /// <summary>T37, the expiry first: it closed the marker and is still inside COMMIT when the result comes. The recording waits and keeps what the expiry stored.</summary>
    [Theory]
    [InlineData("accepted")]
    [InlineData("unknown")]
    [InlineData("deferred")]
    public async Task T37_a_result_that_meets_an_expiry_waits_for_it_and_changes_nothing(string outcome)
    {
        _answer = OutcomeOf(outcome);
        _k.Sender.Gate = new TaskCompletionSource();
        var queued = await _k.QueueAsync();
        var sending = _k.RunEmailAsync();
        await _k.UntilAsync(MarkerOpen, "the marker", queued.Id);
        await _k.InstallCommitHoldAsync("UPDATE", "delivery_attempts");
        await ReachExpiryAsync(queued);

        var expiring = await _k.DuringCommitAsync(() => _k.RunDefaultAsync(), async _ =>
        {
            _k.Sender.Gate.SetResult();
            await _k.UntilAsync(WaitsForNotification, "the recording waiting for the expiry");
        });
        Assert.Equal(1, (await expiring).Succeeded);
        Assert.Equal(JobStepOutcome.Dead, (await sending)!.Outcome);

        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/outcome_unknown pointer dead after 1", await _k.JobAsync(queued.SendJob));
        Assert.Equal(outcome == "accepted" ? 1 : 0, _k.Logs.Of(46005).Count());
        Assert.Single(_k.Sender.Sent);
    }

    /// <summary>An expiry whose own recording answer was lost is repeated and finds the notification final: one effect.</summary>
    [Fact]
    public async Task An_expiry_whose_answer_was_lost_is_repeated_harmlessly()
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await InvitationKit.CreateAsync(db, shareWith: _k, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        await _k.InstallCommitHoldAsync("UPDATE", "notifications");
        var queued = await _k.QueueAsync();
        await ReachExpiryAsync(queued);

        await await k.DuringCommitAsync(() => k.RunDefaultAsync(), _ =>
        {
            relay.ResetAll();
            return Task.CompletedTask;
        });
        await _k.ExpireLeasesAsync();
        await _k.MakeDueAsync(queued.ExpiryJob);
        await _k.RunDefaultAsync();

        Assert.Equal("failed/expired erased", await _k.NotificationAsync(queued.Id));
        Assert.StartsWith("succeeded/- pointer succeeded", await _k.JobAsync(queued.ExpiryJob), StringComparison.Ordinal);
        Assert.Empty(k.Logs.Of(46012));
    }
}
