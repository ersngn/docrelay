using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Email;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>
/// The whole way from the job to an SMTP server and back (N01 design §4.5–§4.7, F5–F7, F21; matrix T9, T17, T21): the real module and the real SMTP sender against a scripted loopback server
/// that fails at one stage. What is stored must say what the server can have, and only a definite failure may be sent again.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class InvitationSmtpTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IsolatedDatabase db = null!;

    public async ValueTask InitializeAsync() => db = await IsolatedDatabase.CreateAsync(fixture, nameof(InvitationSmtpTests));

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(db);

    private static SmtpScript Script(string stage, string reply)
    {
        var answer = reply switch { "stall" => SmtpReply.Stalls, "drop" => SmtpReply.Drops, _ => SmtpReply.Of(reply) };
        return stage switch
        {
            "Greeting" => new SmtpScript { Greeting = answer },
            "MailFrom" => new SmtpScript { MailFrom = answer },
            "RcptTo" => new SmtpScript { RcptTo = answer },
            "Data" => new SmtpScript { Data = answer },
            "AfterData" => new SmtpScript { AfterData = answer },
            _ => new SmtpScript { Quit = answer },
        };
    }

    /// <summary>T9 through the job: stage and fault, what is stored, whether the lane pauses, and how many messages the server took.</summary>
    [Theory]
    [InlineData("Greeting", "421 4.3.2 sentinel.person@example.test later", "queued/service_unavailable payload [1:failed/service_unavailable]", true, 0)]
    [InlineData("Greeting", "drop", "queued/connection_failed payload [1:failed/connection_failed]", true, 0)]
    [InlineData("MailFrom", "550 5.7.1 sender refused", "queued/sender_rejected payload [1:failed/sender_rejected]", true, 0)]
    [InlineData("MailFrom", "530 5.7.0 authentication required", "queued/auth_failed payload [1:failed/auth_failed]", true, 0)]
    [InlineData("MailFrom", "stall", "queued/submission_interrupted payload [1:failed/submission_interrupted]", false, 0)]
    [InlineData("RcptTo", "451 4.3.0 try later", "queued/smtp_4xx payload [1:failed/smtp_4xx]", false, 0)]
    [InlineData("RcptTo", "550 5.1.1 <sentinel.person@example.test> unknown", "bounced/recipient_rejected erased [1:bounced/recipient_rejected]", false, 0)]
    [InlineData("RcptTo", "drop", "queued/submission_interrupted payload [1:failed/submission_interrupted]", false, 0)]
    [InlineData("Data", "554 5.5.1 no valid recipients", "failed/message_rejected erased [1:failed/message_rejected]", false, 0)]
    [InlineData("Data", "drop", "failed/outcome_unknown erased [1:failed/outcome_unknown]", false, 0)]
    [InlineData("AfterData", "452 4.3.1 no space", "queued/smtp_4xx payload [1:failed/smtp_4xx]", false, 1)]
    [InlineData("AfterData", "554 5.6.0 refused", "failed/message_rejected erased [1:failed/message_rejected]", false, 1)]
    [InlineData("AfterData", "stall", "failed/outcome_unknown erased [1:failed/outcome_unknown]", false, 1)]
    [InlineData("AfterData", "drop", "failed/outcome_unknown erased [1:failed/outcome_unknown]", false, 1)]
    [InlineData("Quit", "stall", "sent/- erased sent [1:sent]", false, 1)]
    public async Task T9_each_smtp_stage_is_stored_as_what_the_server_can_have(string stage, string reply, string notification, bool pauses, int received)
    {
        await using var server = ScriptedSmtpServer.Start(Script(stage, reply));
        await using var k = await InvitationKit.CreateAsync(db, smtpPort: server.Port);
        var queued = await k.QueueAsync();

        var report = await k.Runner.RunCycleAsync(Ct);

        Assert.Equal(notification, await k.NotificationAsync(queued.Id));
        Assert.Equal((1, pauses), (report.Claimed, report.PausedUntil is not null));
        await server.SettledAsync();
        Assert.Equal((1, received), (server.Connections, server.MessagesReceived));
        k.AssertNothingLeaked(); // the server's text carried the address
    }

    /// <summary>F6: nothing listens. The lane pauses after one message; the others keep all their attempts.</summary>
    [Fact]
    public async Task T17_an_unreachable_server_costs_one_attempt_of_one_message_per_pause()
    {
        await using var k = await InvitationKit.CreateAsync(db, smtpPort: 9);
        var first = await k.QueueAsync();
        var second = await k.QueueAsync();

        var cycle = await k.Runner.RunCycleAsync(Ct);
        Assert.Equal((1, true), (cycle.Claimed, cycle.PausedUntil is not null));
        Assert.Equal(0, (await k.Runner.RunCycleAsync(Ct)).Claimed);

        Assert.Equal("queued/connection_failed payload [1:failed/connection_failed]", await k.NotificationAsync(first.Id));
        Assert.Equal("queued/- pointer queued after 0", await k.JobAsync(second.SendJob));
    }

    /// <summary>F21: a server that takes messages and never answers. Three uncertain ones, then the lane pauses; the rest of the backlog keeps its attempts.</summary>
    [Fact]
    public async Task T17_a_server_that_hangs_after_the_content_stops_the_lane_after_three_uncertain_messages()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { AfterData = SmtpReply.Stalls });
        await using var k = await InvitationKit.CreateAsync(db, smtpPort: server.Port, settings: new() { ["Email:Smtp:TimeoutSeconds"] = "1" });
        for (var i = 0; i < 5; i++)
        {
            await k.QueueAsync();
        }

        var report = await k.Runner.RunCycleAsync(Ct);

        Assert.Equal((3, true, 3), (report.Claimed, report.PausedUntil is not null, server.MessagesReceived));
        Assert.Equal(3L, await k.H.AdminScalarAsync("SELECT count(*) FROM automation.notifications WHERE status = 'failed' AND last_error_code = 'outcome_unknown'"));
        Assert.Equal(2L, await k.H.AdminScalarAsync("SELECT count(*) FROM automation.notifications WHERE status = 'queued' AND last_error_code IS NULL"));
    }

    /// <summary>
    /// T21, S1, INV-5: every kind of end, one after the other, with sentinels in the address, the name, the secret and the server's and the exceptions' text. No log event of either host graph at
    /// Trace, and no row but the address column that is meant to hold it, contains any of them.
    /// </summary>
    [Fact]
    public async Task T21_no_secret_address_name_or_link_reaches_a_log_a_job_an_attempt_or_a_reason()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript());
        await using var k = await InvitationKit.CreateAsync(db, smtpPort: server.Port);
        await using var throwing = await InvitationKit.CreateAsync(db, shareWith: k, outcome: static (m, _) => throw new InvalidOperationException($"550 {m.To} {m.Subject} {m.TextBody}"));
        await using var refusing = await InvitationKit.CreateAsync(db, shareWith: k, outcome: static (_, _) => BuildingBlocks.Infrastructure.Email.SendOutcome.Permanent("recipient_rejected"));
        await using var ringless = await InvitationKit.CreateAsync(db, shareWith: k, settings: new() { ["Automation:NotificationProtection:KeyDirectory"] = null });

        await k.QueueAsync();
        await k.RunEmailAsync();                                                     // sent over SMTP
        await k.QueueAsync(InvitationKit.Request("tr"));
        await throwing.RunEmailAsync();                                              // the sender throws with everything in its text
        await k.QueueAsync();
        await refusing.RunEmailAsync();
        var keyless = await k.QueueAsync();
        await ringless.RunEmailAsync();                                              // no key
        var corrupt = await k.QueueAsync();
        await k.H.AdminExecAsync("UPDATE automation.notifications SET protected_payload = '\\x09F0C9F0' WHERE id = $1", corrupt.Id);
        await k.RunEmailAsync();
        var expiring = await k.QueueAsync();
        await k.ElapseAsync(expiring.ExpiryJob, TimeSpan.FromHours(73));
        await k.RunDefaultAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => k.TryQueueAsync(InvitationKit.Request() with { RecipientEmail = "sentinel.person@localhost" }));

        Assert.Equal("queued/key_unavailable payload", await k.NotificationAsync(keyless.Id));
        Assert.Equal(1, server.MessagesReceived);
        foreach (var kit in new[] { k, throwing, refusing, ringless })
        {
            kit.AssertNothingLeaked();
            Assert.Contains(kit.Logs.Events, static e => e.Level == LogLevel.Trace || e.Level == LogLevel.Debug); // the capture does see the lowest levels
        }

        foreach (var rows in new[]
                 {
                     "SELECT to_jsonb(n) - 'delivery_address' AS row FROM automation.notifications n", "SELECT to_jsonb(a) AS row FROM automation.delivery_attempts a",
                     "SELECT to_jsonb(j) AS row FROM messaging.jobs j", "SELECT to_jsonb(q) AS row FROM messaging.dispatch_queue q", "SELECT to_jsonb(o) AS row FROM messaging.outbox_messages o",
                 })
        {
            Assert.Equal(0L, await k.H.AdminScalarAsync($"SELECT count(*) FROM ({rows}) r WHERE r.row::text ILIKE '%sentinel%' OR r.row::text ILIKE '%/r/%'"));
        }

        Assert.Equal(6L, await k.H.AdminScalarAsync("SELECT count(*) FROM automation.notifications n WHERE to_jsonb(n)::text ILIKE '%sentinel%'")); // the same search finds the address column
    }
}
