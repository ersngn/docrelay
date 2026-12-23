using DocRelay.Automation.Application.Invitations;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Application.Transactions;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>
/// Sending an invitation with the real module (N01 design §4.5, §5, INV-1, INV-3, INV-4; matrix T1–T6, T12, T13, T20, T23, T28, T36, T38–T40): real PostgreSQL and roles, a recording sender.
/// The central claim: whatever fails and whenever, at most one submission of a notification can have been accepted, and what is stored says what is known.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class InvitationDeliveryTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string MarkerOpen = "SELECT count(*) FROM automation.delivery_attempts WHERE notification_id = $1 AND status = 'sending'";

    private static readonly SendOutcome Deferred = SendOutcome.Transient("smtp_4xx", definitelyNotAccepted: true);

    private IsolatedDatabase db = null!;
    private InvitationKit _k = null!;
    private SendOutcome _answer = SendOutcome.Accepted;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(InvitationDeliveryTests));
        _k = await InvitationKit.CreateAsync(db, outcome: (_, _) => _answer);
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db); // the kit checks INV-5 after every scenario (T21)

    // ---------- the results table (T20, T36) ----------

    [Fact]
    public async Task An_accepted_invitation_is_sent_once_with_its_link_and_the_secret_is_erased()
    {
        var queued = await _k.QueueAsync();

        var step = await _k.RunEmailAsync();

        Assert.Equal((queued.SendJob, JobStepOutcome.Succeeded, ExternalStepResultKind.Accepted), (step!.JobId, step.Outcome, step.ProviderResult!.Kind));
        Assert.Equal("sent/- erased sent [1:sent]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("succeeded/- pointer succeeded after 1", await _k.JobAsync(queued.SendJob));
        var message = Assert.Single(_k.Sender.Sent);
        Assert.Equal((InvitationKit.Recipient, "Sentinel Studio has requested documents from you", queued.SendJob), (message.To, message.Subject, message.CorrelationId));
        Assert.Contains($"{InvitationKit.Origin}/en/r/{InvitationKit.Token}\n", message.TextBody, StringComparison.Ordinal);
        Assert.Contains("Due date: 15 January 2027 17:00 (Europe/Istanbul)", message.TextBody, StringComparison.Ordinal);

        Assert.Null(await _k.RunEmailAsync());
        await _k.ElapseAsync(queued.ExpiryJob, TimeSpan.FromHours(73));
        Assert.Equal(1, (await _k.RunDefaultAsync()).Succeeded); // the expiry finds it final
        Assert.Equal("sent/- erased sent [1:sent]", await _k.NotificationAsync(queued.Id));
        Assert.Single(_k.Sender.Sent);
    }

    public static TheoryData<string, string, string> FinalOutcomes => new()
    {
        { "recipient_rejected", "bounced/recipient_rejected erased [1:bounced/recipient_rejected]", "dead/provider_refused pointer dead after 1" },
        { "message_rejected", "failed/message_rejected erased [1:failed/message_rejected]", "dead/provider_refused pointer dead after 1" },
        { "message_too_large", "failed/message_too_large erased [1:failed/message_too_large]", "dead/payload_invalid pointer dead after 1" },
        { "unknown", "failed/outcome_unknown erased [1:failed/outcome_unknown]", "dead/outcome_unknown pointer dead after 1" },
    };

    [Theory]
    [MemberData(nameof(FinalOutcomes))]
    public async Task A_final_outcome_ends_the_invitation_at_once_and_erases_the_secret(string outcome, string notification, string job)
    {
        _answer = outcome == "unknown" ? SendOutcome.Transient("submission_interrupted") : SendOutcome.Permanent(outcome);
        var queued = await _k.QueueAsync();

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal(notification, await _k.NotificationAsync(queued.Id));
        Assert.Equal(job, await _k.JobAsync(queued.SendJob));
        Assert.Null(await _k.RunEmailAsync());
        Assert.Single(_k.Sender.Sent);
    }

    [Fact]
    public async Task A_definite_failure_is_retried_with_backoff_and_the_same_message_id_until_the_last_attempt()
    {
        _answer = Deferred;
        var queued = await _k.QueueAsync();
        var attempts = new List<string>();
        for (var attempt = 1; attempt <= 7; attempt++)
        {
            Assert.Equal(JobStepOutcome.Retried, (await _k.RunEmailAsync())!.Outcome);
            attempts.Add($"{attempt}:failed/smtp_4xx");
            Assert.Equal($"queued/smtp_4xx payload [{string.Join(", ", attempts)}]", await _k.NotificationAsync(queued.Id));
            var cap = Math.Min(Math.Pow(2, attempt - 1), 120); // minutes: 1, 2, 4 … at most two hours
            Assert.Equal(1L, await _k.H.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE job_id = $1 AND status = 'queued' AND available_at <= now() + make_interval(secs => $2)",
                queued.SendJob, cap * 60 + 1));
            await _k.MakeDueAsync(queued.SendJob);
        }

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome); // T36: a 4xx on the last attempt keeps its code

        attempts.Add("8:failed/smtp_4xx");
        Assert.Equal($"failed/smtp_4xx erased [{string.Join(", ", attempts)}]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/attempts_exhausted pointer dead after 8", await _k.JobAsync(queued.SendJob));
        Assert.Equal(8, _k.Sender.Sent.Count);
        Assert.Equal(queued.SendJob, Assert.Single(_k.Sender.Sent.Select(static m => m.CorrelationId).Distinct()));
    }

    [Fact]
    public async Task An_attempt_after_a_definite_failure_can_succeed_and_clears_the_reason()
    {
        _answer = Deferred;
        var queued = await _k.QueueAsync();
        await _k.RunEmailAsync();
        await _k.MakeDueAsync(queued.SendJob);
        _answer = SendOutcome.Accepted;

        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent/- erased sent [1:failed/smtp_4xx, 2:sent]", await _k.NotificationAsync(queued.Id));
    }

    // ---------- crashes and races (T1, T2, T3, T5, T6) ----------

    /// <summary>T1, T5, F3, F8: the server took the message, Worker A does not answer any more, its lease ends and Worker B claims. B sends nothing; A's late result changes nothing.</summary>
    [Fact]
    public async Task T1_a_message_in_flight_when_the_lease_ends_is_never_sent_by_the_next_worker()
    {
        _k.Sender.Gate = new TaskCompletionSource();
        var queued = await _k.QueueAsync();
        var stalled = _k.RunEmailAsync();
        await _k.UntilAsync(MarkerOpen, "the marker of attempt 1", queued.Id);
        await _k.Sender.Started.WaitAsync(Ct);
        await _k.ExpireLeasesAsync();

        await using var other = await InvitationKit.CreateAsync(db, shareWith: _k);
        Assert.Equal(JobStepOutcome.Dead, (await other.RunEmailAsync())!.Outcome);

        Assert.Empty(other.Sender.Sent);
        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/outcome_unknown pointer dead after 2", await _k.JobAsync(queued.SendJob));

        _k.Sender.Gate.SetResult();
        Assert.Equal(JobStepOutcome.Abandoned, (await stalled)!.Outcome);
        Assert.Single(_k.Sender.Sent); // the one submission there ever was
        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/outcome_unknown pointer dead after 2", await _k.JobAsync(queued.SendJob));
        Assert.Single(_k.Logs.Of(46004)); // the loss is not silent
    }

    /// <summary>Marker 1 stays open because nothing of attempt 1 can be recorded: a Worker that lost its database right after the server took the message.</summary>
    private async Task<QueuedInvitation> WithUnrecordedAcceptanceAsync(InvitationKit k, int attemptsBefore = 0)
    {
        var queued = await k.QueueAsync();
        await k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET attempt_count = $2 WHERE job_id = $1", queued.SendJob, attemptsBefore);
        await k.RefuseUpdatesAsync("delivery_attempts");
        Assert.Equal(JobStepOutcome.Abandoned, (await k.RunEmailAsync())!.Outcome);
        await k.AllowUpdatesAsync("delivery_attempts");
        Assert.Equal($"sending/- payload [{attemptsBefore + 1}:sending]", await k.NotificationAsync(queued.Id));
        Assert.Single(k.Sender.Sent);
        await k.ExpireLeasesAsync();
        return queued;
    }

    /// <summary>T12 (always failing) and F4: the next claim finds the marker and records an unknown outcome.</summary>
    [Fact]
    public async Task T12_an_acceptance_that_could_not_be_recorded_becomes_unknown_and_is_not_sent_again()
    {
        var queued = await WithUnrecordedAcceptanceAsync(_k);

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("failed/outcome_unknown erased [1:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Single(_k.Sender.Sent);
    }

    /// <summary>T2, T3, F19: attempt 2 does not even get to look, because its preparation fails. Its "definitely not sent" is about attempt 2 only; marker 1 decides. On the last attempt too.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task T2_a_later_attempt_that_fails_to_prepare_never_closes_an_earlier_marker_as_not_sent(int attemptsBefore)
    {
        var leases = new ScriptedLeases();
        await using var k = await InvitationKit.CreateAsync(db, leases: leases);
        var queued = await WithUnrecordedAcceptanceAsync(k, attemptsBefore);
        leases.ThrowOnCall.Add(leases.Calls + 4); // start (authorization, lock), then prepare (authorization, lock): the last check of the preparation fails

        Assert.Equal(JobStepOutcome.Dead, (await k.RunEmailAsync())!.Outcome);

        Assert.Single(k.Logs.Of(46002)); // the preparation did fail
        Assert.Equal($"failed/outcome_unknown erased [{attemptsBefore + 1}:failed/outcome_unknown]", await k.NotificationAsync(queued.Id));
        Assert.Equal($"dead/outcome_unknown pointer dead after {attemptsBefore + 2}", await k.JobAsync(queued.SendJob));
        Assert.Null(await k.RunEmailAsync());
        Assert.Single(k.Sender.Sent);
    }

    /// <summary>T3: a last claim that never started, over the open marker of the attempt before it. Finalization has no result and no matching number, only the marker.</summary>
    [Fact]
    public async Task T3_a_last_claim_that_never_started_ends_unknown_over_an_earlier_marker()
    {
        var queued = await WithUnrecordedAcceptanceAsync(_k, attemptsBefore: 6);
        await _k.ExhaustAsync(queued.SendJob); // claim 8 was taken and lost

        Assert.Equal(1, (await _k.RunDefaultAsync()).DeadLettered);

        Assert.Equal("failed/outcome_unknown erased [7:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/outcome_unknown pointer dead after 8", await _k.JobAsync(queued.SendJob));
        Assert.Single(_k.Sender.Sent);
    }

    /// <summary>T3, T13: eight claims whose Workers died before anything was recorded. There is no code to keep, so the job's own is stored.</summary>
    [Fact]
    public async Task T3_eight_claims_without_a_recording_end_with_the_jobs_own_reason()
    {
        var queued = await _k.QueueAsync();
        for (var claim = 1; claim <= 8; claim++)
        {
            Assert.Equal(claim, (await _k.ClaimEmailAsync()).Attempt);
            await _k.ExpireLeasesAsync();
        }

        Assert.Equal(1, (await _k.RunDefaultAsync()).DeadLettered);

        Assert.Equal("failed/attempts_exhausted erased", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/attempts_exhausted pointer dead after 8", await _k.JobAsync(queued.SendJob));
        Assert.Empty(_k.Sender.Sent);
    }

    /// <summary>T6: the last attempt is in flight when its lease ends, and the default loop finalizes it. The late acceptance changes nothing.</summary>
    [Fact]
    public async Task T6_the_last_attempt_finalized_during_its_send_is_unknown_and_stays_so()
    {
        _k.Sender.Gate = new TaskCompletionSource();
        var queued = await _k.QueueAsync();
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET attempt_count = 7 WHERE job_id = $1", queued.SendJob);
        var sending = _k.RunEmailAsync();
        await _k.UntilAsync(MarkerOpen, "the marker of attempt 8", queued.Id);
        await _k.ExpireLeasesAsync();

        Assert.Equal(1, (await _k.RunDefaultAsync()).DeadLettered);
        Assert.Equal("failed/outcome_unknown erased [8:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));

        _k.Sender.Gate.SetResult();
        Assert.Equal(JobStepOutcome.Abandoned, (await sending)!.Outcome);
        Assert.Equal("failed/outcome_unknown erased [8:failed/outcome_unknown]", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/outcome_unknown pointer dead after 8", await _k.JobAsync(queued.SendJob));
        Assert.Single(_k.Sender.Sent);
    }

    // ---------- lost and failed commits with the real handler (T4, T12) ----------

    [Fact]
    public async Task T4_a_marker_whose_commit_failed_means_no_send_and_the_next_attempt_sends_once()
    {
        await _k.InstallCommitHoldAsync("INSERT", "delivery_attempts");
        var queued = await _k.QueueAsync();

        var running = await _k.DuringCommitAsync(() => _k.RunEmailAsync(), async admin =>
        {
            await using var kill = new NpgsqlCommand(
                "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE query = 'COMMIT' AND wait_event_type = 'Lock' AND datname = current_database()", admin);
            Assert.Equal(1L, (long)(await kill.ExecuteScalarAsync(Ct))!);
        });
        Assert.Equal(JobStepOutcome.Retried, (await running)!.Outcome);

        Assert.Empty(_k.Sender.Sent);
        Assert.Equal("queued/handler_failed payload", await _k.NotificationAsync(queued.Id));
        await _k.MakeDueAsync(queued.SendJob);
        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent/- erased sent [2:sent]", await _k.NotificationAsync(queued.Id));
        Assert.Single(_k.Sender.Sent);
    }

    /// <summary>T4, T36: the marker is committed, but its commit answer is lost. This process knows that it never called the sender, so the attempt ends with a definite code, on the last
    /// attempt too; only the marker of another attempt would be uncertain (T2).</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task T4_a_marker_whose_commit_answer_was_lost_is_closed_as_not_sent(int attemptsBefore)
    {
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await InvitationKit.CreateAsync(db, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        await k.InstallCommitHoldAsync("INSERT", "delivery_attempts");
        var queued = await k.QueueAsync();
        await k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET attempt_count = $2 WHERE job_id = $1", queued.SendJob, attemptsBefore);

        var running = await k.DuringCommitAsync(() => k.RunEmailAsync(), async _ =>
        {
            relay.ResetAll();
            await k.UntilAsync("""
                SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'docrelay_app' AND state = 'active' AND wait_event_type = 'Lock'
                  AND query ILIKE '%messaging.jobs%FOR UPDATE%'
                """, "the recording waiting for the lost commit");
            Assert.Empty(k.Sender.Sent);
        });
        var outcome = (await running)!.Outcome;

        Assert.Empty(k.Sender.Sent);
        if (attemptsBefore > 0)
        {
            Assert.Equal(JobStepOutcome.Dead, outcome);
            Assert.Equal("failed/handler_failed erased [8:failed/handler_failed]", await k.NotificationAsync(queued.Id));
            Assert.Equal("dead/attempts_exhausted pointer dead after 8", await k.JobAsync(queued.SendJob));
            return;
        }

        Assert.Equal(JobStepOutcome.Retried, outcome);
        Assert.Equal("queued/handler_failed payload [1:failed/handler_failed]", await k.NotificationAsync(queued.Id));
        await k.MakeDueAsync(queued.SendJob);
        Assert.Equal(JobStepOutcome.Succeeded, (await k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent/- erased sent [1:failed/handler_failed, 2:sent]", await k.NotificationAsync(queued.Id));
        Assert.Single(k.Sender.Sent);
    }

    /// <summary>T12: the first recording fails, the second works. Only the recording is repeated.</summary>
    [Fact]
    public async Task T12_a_recording_that_fails_once_is_repeated_without_sending_again()
    {
        var options = new JobRuntimeOptions();
        await using var k = await InvitationKit.CreateAsync(db, options: options);
        options.RecordingRetryDelays = new HookedDelays(2, () => k.AllowUpdatesAsync("delivery_attempts").GetAwaiter().GetResult());
        var queued = await k.QueueAsync();
        await k.RefuseUpdatesAsync("delivery_attempts");

        Assert.Equal(JobStepOutcome.Succeeded, (await k.RunEmailAsync())!.Outcome);

        Assert.Equal("sent/- erased sent [1:sent]", await k.NotificationAsync(queued.Id));
        Assert.Single(k.Sender.Sent);
    }

    /// <summary>T12: the recording was applied but its answer was lost, for each kind of result.</summary>
    [Theory]
    [InlineData("accepted", "sent/- erased sent [1:sent]", "succeeded/- pointer succeeded after 1", 1)]
    [InlineData("recipient_rejected", "bounced/recipient_rejected erased [1:bounced/recipient_rejected]", "dead/provider_refused pointer dead after 1", 1)]
    [InlineData("unknown", "failed/outcome_unknown erased [1:failed/outcome_unknown]", "dead/outcome_unknown pointer dead after 1", 1)]
    [InlineData("deferred", "sent/- erased sent [1:failed/smtp_4xx, 2:sent]", "succeeded/- pointer succeeded after 2", 2)]
    public async Task T12_a_recording_whose_answer_was_lost_is_repeated_harmlessly(string outcome, string notification, string job, int sends)
    {
        var answer = outcome switch
        {
            "accepted" => SendOutcome.Accepted,
            "deferred" => Deferred,
            "unknown" => SendOutcome.Transient("submission_interrupted"),
            _ => SendOutcome.Permanent(outcome),
        };
        await using var relay = new TcpRelay(db.RuntimeConnectionString);
        await using var k = await InvitationKit.CreateAsync(db, outcome: (_, _) => answer, runtime: csb =>
        {
            csb.MaxPoolSize = 2;
            relay.Route(csb);
        });
        await k.InstallCommitHoldAsync("UPDATE", "delivery_attempts");
        var queued = await k.QueueAsync();

        await await k.DuringCommitAsync(() => k.RunEmailAsync(), _ =>
        {
            relay.ResetAll();
            return Task.CompletedTask;
        });
        answer = SendOutcome.Accepted;
        await k.ExpireLeasesAsync();
        await k.RunEmailAsync();

        Assert.Equal((notification, job, sends), (await k.NotificationAsync(queued.Id), await k.JobAsync(queued.SendJob), k.Sender.Sent.Count));
    }

    // ---------- what cannot be sent (T13, T20, T23, T28, T39) ----------

    /// <summary>T13, F22: a finalization needs no payload and no key, so a corrupt payload without a ring cannot keep it from ending.</summary>
    [Fact]
    public async Task T13_an_exhausted_job_with_a_corrupt_payload_and_no_key_ring_still_ends_and_erases()
    {
        var queued = await _k.QueueAsync();
        await _k.H.AdminExecAsync("UPDATE automation.notifications SET protected_payload = '\\x00' WHERE id = $1", queued.Id);
        Directory.Delete(_k.Keys, recursive: true);
        try
        {
            await _k.ExhaustAsync(queued.SendJob);
            Assert.Equal(1, (await _k.RunDefaultAsync()).DeadLettered);
        }
        finally
        {
            Directory.CreateDirectory(_k.Keys);
        }

        Assert.Equal("failed/attempts_exhausted erased", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/attempts_exhausted pointer dead after 8", await _k.JobAsync(queued.SendJob));
        Assert.Empty(_k.Logs.Of(46001));
    }

    public static TheoryData<string> Alterations =>
    [
        "UPDATE automation.notifications SET delivery_address = 'attacker@example.test' WHERE id = $1",
        "UPDATE automation.notifications SET locale = 'tr' WHERE id = $1",
        "UPDATE automation.notifications SET payload_expires_at = payload_expires_at + interval '1 day' WHERE id = $1",
        "UPDATE automation.notifications SET kind = 'reminder' WHERE id = $1",
        "UPDATE automation.notifications SET protected_payload = '\\x09F0C9F0' WHERE id = $1",
        "UPDATE automation.notifications n SET protected_payload = o.protected_payload FROM automation.notifications o WHERE n.id = $1 AND o.id <> n.id", // another invitation's payload
    ];

    /// <summary>T20, F14: the stored row was altered, or holds another row's payload.</summary>
    [Theory]
    [MemberData(nameof(Alterations))]
    public async Task T20_an_altered_row_is_never_sent(string alteration)
    {
        var other = await _k.QueueAsync();
        var queued = await _k.QueueAsync();
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET available_at = now() + interval '1 day' WHERE job_id = $1", other.SendJob);
        await _k.H.AdminExecAsync(alteration, queued.Id);

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("failed/payload_invalid erased", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/payload_invalid pointer dead after 1", await _k.JobAsync(queued.SendJob));
        Assert.Equal(queued.Id.ToString(), Assert.Single(_k.Logs.Of(47002)).Fields["NotificationId"]);
        Assert.Equal("queued/- payload", await _k.NotificationAsync(other.Id));
        Assert.Empty(_k.Sender.Sent);
    }

    /// <summary>T28: too late, by the database's clock: under five minutes left, or over.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T28_an_invitation_with_too_little_time_left_expires_instead_of_being_sent(bool over)
    {
        var queued = await _k.QueueAsync(InvitationKit.Request() with { LinkExpiresAt = DateTimeOffset.UtcNow.AddMinutes(4) });
        if (over)
        {
            await _k.H.AdminExecAsync("UPDATE automation.notifications SET payload_expires_at = now() - interval '1 second' WHERE id = $1", queued.Id);
        }

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);

        Assert.Equal("failed/expired erased", await _k.NotificationAsync(queued.Id));
        Assert.Equal("dead/expired pointer dead after 1", await _k.JobAsync(queued.SendJob));
        Assert.Empty(_k.Sender.Sent);
    }

    /// <summary>T23: a job of one workspace that names another workspace's notification finds nothing, sends nothing and changes nothing there. "Not found" is not "done".</summary>
    [Fact]
    public async Task T23_a_job_that_names_another_tenants_notification_cannot_run()
    {
        var stranger = Guid.CreateVersion7();
        await _k.H.SeedWorkspaceAsync(stranger);
        var victim = await _k.QueueAsync();
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET available_at = now() + interval '1 day' WHERE job_id = ANY ($1)", new[] { victim.SendJob, victim.ExpiryJob });
        var (send, expire) = await _k.InWorkspaceAsync(async (services, ct) =>
        {
            var jobs = services.GetRequiredService<IJobScheduler>();
            return TransactionOutcome.Commit((await jobs.ScheduleAsync(NotificationJobs.SendInvitation, victim.Id, null, ct), await jobs.ScheduleAsync(NotificationJobs.ExpireNotification, victim.Id, null, ct)));
        }, stranger);

        Assert.Equal(JobStepOutcome.Dead, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("dead/scope_mismatch pointer dead after 1", await _k.JobAsync(send));

        for (var attempt = 1; attempt <= 20; attempt++)
        {
            await _k.MakeDueAsync(expire);
            await _k.RunDefaultAsync();
        }

        Assert.Equal("dead/handler_failed pointer dead after 20", await _k.JobAsync(expire));
        var dead = Assert.Single(_k.Logs.Of(46012)); // §4.4: an expiry that ends dead is a distinct error
        Assert.Equal((Microsoft.Extensions.Logging.LogLevel.Error, "automation.expire_notification", "handler_failed"), (dead.Level, dead.Fields["JobType"], dead.Fields["Code"]));
        Assert.Equal("queued/- payload", await _k.NotificationAsync(victim.Id));
        Assert.Empty(_k.Sender.Sent);
    }

    /// <summary>T23: a send job whose pointer is in the default lane would pass by the email lane's gate. It is never sent; what may have been accepted before stays uncertain.</summary>
    [Theory]
    [InlineData(false, "failed/scope_mismatch erased")]
    [InlineData(true, "failed/outcome_unknown erased [1:failed/outcome_unknown]")]
    public async Task T23_a_send_job_in_the_default_lane_is_never_sent(bool sentBefore, string notification)
    {
        var queued = sentBefore ? await WithUnrecordedAcceptanceAsync(_k) : await _k.QueueAsync();
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET lane = 'default' WHERE job_id = $1", queued.SendJob);

        Assert.Equal(1, (await _k.RunDefaultAsync()).DeadLettered);

        Assert.Equal(notification, await _k.NotificationAsync(queued.Id));
        Assert.Equal($"dead/scope_mismatch pointer dead after {(sentBefore ? 2 : 1)}", await _k.JobAsync(queued.SendJob));
        Assert.Equal(sentBefore ? 1 : 0, _k.Sender.Sent.Count);
    }

    /// <summary>T39, F13: a payload whose key the Worker's ring does not hold waits two hours or more, on the last attempt it ends; the lane goes on.</summary>
    [Fact]
    public async Task T39_a_wrong_key_ring_delays_its_message_by_two_hours_and_never_pauses_the_lane()
    {
        await using var other = await InvitationKit.CreateAsync(db);          // another deployment's ring …
        await other.TryQueueAsync(InvitationKit.Request());                   // … with a key of its own
        await using var wrong = await InvitationKit.CreateAsync(db, shareWith: _k, settings: new() { ["Automation:NotificationProtection:KeyDirectory"] = other.Keys });
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET available_at = now() + interval '1 day'"); // only what follows is due
        var queued = await _k.QueueAsync();

        var report = await wrong.Runner.RunCycleAsync(Ct);

        Assert.Equal((1, (string?)null, (DateTimeOffset?)null), (report.Claimed, report.ClosedReason, report.PausedUntil));
        Assert.Equal("queued/key_unavailable payload", await _k.NotificationAsync(queued.Id));
        Assert.Equal(1L, await _k.H.AdminScalarAsync("SELECT count(*) FROM messaging.dispatch_queue WHERE job_id = $1 AND status = 'queued' AND available_at > now() + interval '119 minutes'",
            queued.SendJob));

        // Corrected in time: the next attempt sends it.
        await _k.ElapseAsync(queued.SendJob, TimeSpan.FromHours(4));
        Assert.Equal(JobStepOutcome.Succeeded, (await _k.RunEmailAsync())!.Outcome);
        Assert.Equal("sent/- erased sent [2:sent]", await _k.NotificationAsync(queued.Id));

        // Never corrected: the last attempt ends it.
        var lost = await _k.QueueAsync();
        await _k.H.AdminExecAsync("UPDATE messaging.dispatch_queue SET attempt_count = 7 WHERE job_id = $1", lost.SendJob);
        Assert.Equal(JobStepOutcome.Dead, (await wrong.RunEmailAsync())!.Outcome);
        Assert.Equal("failed/key_unavailable erased", await _k.NotificationAsync(lost.Id));
        Assert.Empty(wrong.Sender.Sent);
    }

    /// <summary>T39: unknown outcomes that come from old markers, and expired jobs, are no sign of a hanging server: the lane never pauses for them.</summary>
    [Fact]
    public async Task T39_old_markers_and_expired_invitations_among_good_ones_never_pause_the_lane()
    {
        for (var i = 0; i < 4; i++)
        {
            var old = await _k.QueueAsync();
            await _k.H.AdminExecAsync("""
                INSERT INTO automation.delivery_attempts (id, workspace_id, notification_id, attempt_no, provider, status) VALUES ($1, $2, $3, 1, 'smtp', 'sending')
                """, Guid.CreateVersion7(), _k.Workspace, old.Id);
            await _k.QueueAsync(InvitationKit.Request() with { LinkExpiresAt = DateTimeOffset.UtcNow.AddMinutes(4) });
        }

        var good = new[] { await _k.QueueAsync(), await _k.QueueAsync() };

        var report = await _k.Runner.RunCycleAsync(Ct);

        Assert.Equal((10, (DateTimeOffset?)null), (report.Claimed, report.PausedUntil));
        Assert.Equal(good.Select(static g => g.SendJob).Order(), _k.Sender.Sent.Select(static m => m.CorrelationId).Order());
    }

    // ---------- the lane (T15, T40) ----------

    public static TheoryData<string, string?> ClosedSettings => new()
    {
        { "Automation:EmailDelivery:Enabled", "false" }, { "Email:Smtp:Host", null }, { "Automation:EmailDelivery:RecipientOrigin", "http://portal.example.test" },
        { "Automation:NotificationProtection:KeyDirectory", null },
    };

    /// <summary>T15, F11 per condition with the real gate: nothing is claimed, no attempt is used, and the default lane goes on.</summary>
    [Theory]
    [MemberData(nameof(ClosedSettings))]
    public async Task T15_a_closed_gate_uses_no_attempt_while_the_default_lane_works(string setting, string? value)
    {
        await using var k = await InvitationKit.CreateAsync(db, shareWith: _k, smtpPort: 9, settings: new() { [setting] = value });
        var queued = await _k.QueueAsync();
        var expired = await _k.QueueAsync();
        await _k.ElapseAsync(expired.ExpiryJob, TimeSpan.FromHours(73));

        var report = await k.Runner.RunCycleAsync(Ct);

        Assert.Equal(0, report.Claimed);
        Assert.StartsWith(setting.StartsWith("Email", StringComparison.Ordinal) ? "Email:Smtp" : setting, report.ClosedReason, StringComparison.Ordinal);
        Assert.Equal("queued/- pointer queued after 0", await _k.JobAsync(queued.SendJob));
        Assert.Equal(1, (await k.RunDefaultAsync()).Succeeded); // F15: the expiry needs none of it
        Assert.Equal("failed/expired erased", await _k.NotificationAsync(expired.Id));
        Assert.Equal("queued/- payload", await _k.NotificationAsync(queued.Id));
    }

    /// <summary>T15, F11: one damaged file in the key directory, for example an interrupted copy, makes the ring unreadable. A Worker that starts then keeps the lane closed at every check; a
    /// lane that opened without a ring would use up all attempts of every waiting invitation.</summary>
    [Fact]
    public async Task T15_a_damaged_key_file_closes_the_lane_at_every_check_and_uses_no_attempt()
    {
        var queued = await _k.QueueAsync();
        await File.WriteAllTextAsync(Path.Combine(_k.Keys, "key-damaged.xml"), "", Ct);
        await using var k = await InvitationKit.CreateAsync(db, shareWith: _k);

        for (var check = 1; check <= 3; check++)
        {
            var report = await k.Runner.RunCycleAsync(Ct);
            Assert.Equal((0, "Automation:NotificationProtection:KeyDirectory (no usable key)"), (report.Claimed, report.ClosedReason));
        }

        Assert.Equal("queued/- pointer queued after 0", await _k.JobAsync(queued.SendJob));
        Assert.Equal("queued/- payload", await _k.NotificationAsync(queued.Id));
    }

    /// <summary>T40: the switch is turned off while an email is being sent. That one is finished and recorded; no other is claimed.</summary>
    [Fact]
    public async Task T40_switching_off_during_a_send_records_it_and_claims_no_more()
    {
        InvitationKit? kit = null;
        await using var k = kit = await InvitationKit.CreateAsync(db, shareWith: _k, outcome: (_, _) =>
        {
            var settings = kit!.H.Worker.GetRequiredService<IConfigurationRoot>();
            settings["Automation:EmailDelivery:Enabled"] = "false";
            settings.Reload();
            return SendOutcome.Accepted;
        });
        var first = await _k.QueueAsync();
        var second = await _k.QueueAsync();

        var report = await k.Runner.RunCycleAsync(Ct);

        Assert.Equal((1, "Automation:EmailDelivery:Enabled (off)"), (report.Claimed, report.ClosedReason));
        Assert.Equal("sent/- erased sent [1:sent]", await _k.NotificationAsync(first.Id));
        Assert.Equal("queued/- pointer queued after 0", await _k.JobAsync(second.SendJob));
        Assert.Equal("queued/- payload", await _k.NotificationAsync(second.Id));
    }
}
