using System.Diagnostics;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.IntegrationTests.Database;
using Microsoft.Extensions.Logging;

namespace DocRelay.IntegrationTests.Email;

/// <summary>
/// The adapter contract (ADR-015 §8, Amendment A7; matrix A1–A14, A15 in the unit tests): every <see cref="IEmailSender"/>
/// adapter must pass it. The SMTP adapter runs against Mailpit (the real submission path) and a scripted loopback SMTP
/// endpoint (TLS, stalls, drops and exact replies at each stage). All addresses are synthetic; nothing leaves the machine.
/// <para>Amendment A13 (N01; T9, T10): the mark "definitely not accepted" is part of every compared outcome. A7, A8, A10 and A13 compare whole outcomes, so they now also
/// prove that an interruption after the recipient was accepted is <b>not</b> marked.</para>
/// </summary>
public sealed class EmailSenderContractTests(MailpitFixture mailpit) : IClassFixture<MailpitFixture>, IAsyncLifetime
{
    private const string Recipient = "recipient@example.test";
    private const string SentinelAddress = "sentinel-7f3a@leak.example";
    private const string SentinelText = "SENTINEL-SERVER-TEXT-4b1c";
    private const string SentinelPassword = "sentinel-password-91d2";
    private readonly EventCapture _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await mailpit.ClearAsync();

    public ValueTask DisposeAsync()
    {
        // L1 for the adapter: no recipient, sentinel, password or server text in any event, at any level.
        Assert.All(_logs.Lines, line =>
        {
            foreach (var sentinel in new[] { Recipient, SentinelAddress, SentinelText, SentinelPassword, "verify-email" })
            {
                Assert.DoesNotContain(sentinel, line, StringComparison.OrdinalIgnoreCase);
            }
        });
        return ValueTask.CompletedTask;
    }

    private static EmailMessage Message(string to = Recipient, string? html = null) => new(
        to,
        "DocRelay için e-posta adresinizi doğrulayın",
        "Hesabınızı tamamlayın: https://portal.example.test/tr/verify-email#token=x",
        html ?? "<p>Hesabınızı <b>tamamlayın</b></p>",
        Guid.CreateVersion7());

    private SmtpEmailSender Sender(SmtpOptions options)
    {
        Assert.Empty(options.Problems("Testing"));
        var factory = LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        return new SmtpEmailSender(options, factory.CreateLogger<SmtpEmailSender>());
    }

    private static SmtpOptions Plain(int port, int timeoutSeconds = 5) => new()
    {
        Host = "127.0.0.1",
        Port = port,
        Security = SmtpSecurity.None,
        AllowUnencryptedLoopback = true,
        FromAddress = "no-reply@docrelay.example.test",
        FromName = "DocRelay",
        MessageIdDomain = "docrelay.example.test",
        TimeoutSeconds = timeoutSeconds,
    };

    private static SmtpOptions Tls(int port, SmtpSecurity security, string? anchor) => new()
    {
        Host = "127.0.0.1",
        Port = port,
        Security = security,
        FromAddress = "no-reply@docrelay.example.test",
        MessageIdDomain = "docrelay.example.test",
        TimeoutSeconds = 5,
        TrustedCertificateAuthorityPath = anchor,
    };

    [Fact]
    public async Task A1_accepted_by_mailpit_with_the_configured_sender_utf8_subject_both_parts_and_a_stable_message_id()
    {
        var message = Message();
        var outcome = await Sender(Plain(mailpit.Port)).SendAsync(message, Ct);

        Assert.Equal(SendOutcome.Accepted, outcome);
        var received = Assert.Single(await mailpit.WaitForMessagesAsync(1));
        Assert.Equal("no-reply@docrelay.example.test", received.From.Address);
        Assert.Equal("DocRelay", received.From.Name);
        Assert.Equal(Recipient, Assert.Single(received.To).Address);
        Assert.Equal(message.Subject, received.Subject);
        Assert.Equal($"{message.CorrelationId:D}@docrelay.example.test", received.MessageId);
        var body = (await mailpit.BodyAsync(received.Id))!;
        Assert.Contains("tamamlayın", body.Text, StringComparison.Ordinal);
        Assert.Contains("<b>tamamlayın</b>", body.Html, StringComparison.Ordinal);
        Assert.Contains("multipart/alternative", await mailpit.RawAsync(received.Id), StringComparison.OrdinalIgnoreCase);

        // Every attempt of one message carries the same Message-ID.
        Assert.Equal(SendOutcome.Accepted, await Sender(Plain(mailpit.Port)).SendAsync(message, Ct));
        var both = await mailpit.WaitForMessagesAsync(2);
        Assert.All(both, m => Assert.Equal(received.MessageId, m.MessageId));
    }

    [Fact]
    public async Task A1_accepted_only_after_the_final_250()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { AfterData = SmtpReply.Stalls });
        var outcome = await Sender(Plain(server.Port, timeoutSeconds: 2)).SendAsync(Message(), Ct);

        Assert.NotEqual(EmailSendStatus.Accepted, outcome.Status);
        Assert.Equal(1, server.MessagesReceived); // the whole message arrived, but no 250 came back
    }

    [Theory]
    [InlineData(SmtpSecurity.SslOnConnect)]
    [InlineData(SmtpSecurity.StartTls)]
    public async Task A2_tls_with_the_configured_trust_anchor_is_accepted_and_an_untrusted_certificate_is_refused(SmtpSecurity security)
    {
        using var ca = TestCertificateAuthority.Create();
        var script = new SmtpScript { ImplicitTls = security == SmtpSecurity.SslOnConnect, OfferStartTls = security == SmtpSecurity.StartTls };
        await using (var server = ScriptedSmtpServer.Start(script, ca.Server))
        {
            Assert.Equal(SendOutcome.Accepted, await Sender(Tls(server.Port, security, ca.RootPemPath)).SendAsync(Message(), Ct));
            Assert.Equal(1, server.MessagesReceived);
        }

        // The same server certificate without its root configured (MailKit's default validation), and with another
        // throwaway root as the anchor: refused before any MAIL FROM.
        using var other = TestCertificateAuthority.Create("Another test root");
        foreach (var anchor in new[] { null, other.RootPemPath })
        {
            await using var server = ScriptedSmtpServer.Start(script, ca.Server);
            var refused = await Sender(Tls(server.Port, security, anchor)).SendAsync(Message(), Ct);
            Assert.Equal(SendOutcome.Transient("tls_failed", serverUnavailable: true, definitelyNotAccepted: true), refused);
            Assert.DoesNotContain("MAIL", server.Verbs);
        }
    }

    [Fact]
    public async Task A3_starttls_is_never_downgraded_when_the_server_does_not_offer_it()
    {
        using var ca = TestCertificateAuthority.Create();
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { OfferStartTls = false }, ca.Server);

        var outcome = await Sender(Tls(server.Port, SmtpSecurity.StartTls, ca.RootPemPath)).SendAsync(Message(), Ct);

        Assert.Equal(SendOutcome.Transient("tls_failed", serverUnavailable: true, definitelyNotAccepted: true), outcome);
        Assert.DoesNotContain("MAIL", server.Verbs);
        Assert.Equal(0, server.MessagesReceived);
    }

    /// <summary>A reply to a command of the submission is always definite, whatever extensions the server offers (T9, T10): a 4xx may work later, a 5xx for the recipient or the message is final,
    /// and what every message would get now (a refused sender, a login the server demands) marks the server unavailable.</summary>
    [Theory]
    [InlineData("RcptTo", "451 4.3.0 try later", EmailSendStatus.TransientFailure, "smtp_4xx", false)]
    [InlineData("RcptTo", "550 5.1.1 no such user", EmailSendStatus.PermanentFailure, "recipient_rejected", false)]
    [InlineData("AfterData", "452 4.3.1 insufficient storage", EmailSendStatus.TransientFailure, "smtp_4xx", false)]
    [InlineData("AfterData", "554 5.6.0 message rejected", EmailSendStatus.PermanentFailure, "message_rejected", false)]
    [InlineData("MailFrom", "550 5.7.1 sender not allowed", EmailSendStatus.TransientFailure, "sender_rejected", true)]
    [InlineData("MailFrom", "451 4.7.1 sender deferred", EmailSendStatus.TransientFailure, "sender_rejected", true)]
    [InlineData("Greeting", "421 4.3.2 service not available", EmailSendStatus.TransientFailure, "service_unavailable", true)]
    [InlineData("RcptTo", "554 5.7.1 relay access denied", EmailSendStatus.PermanentFailure, "recipient_rejected", false)]
    [InlineData("Data", "451 4.3.0 try later", EmailSendStatus.TransientFailure, "smtp_4xx", false)]
    public Task A5_replies_are_classified_by_stage_and_status(string stage, string reply, EmailSendStatus status, string code, bool unavailable) =>
        AssertAnswerAsync(stage, reply, Definite(status, code, unavailable));

    /// <summary>Amendment A13: two definite answers that have always been reported as interruptions, a login the server demands (530) and a refused DATA. For Identity's relay they stay that, because
    /// N01's design leaves its behaviour alone (§4.7); the exact answer is passed on beside it for the invitation emails.</summary>
    [Theory]
    [InlineData("Data", "554 5.5.1 no valid recipients", EmailSendStatus.PermanentFailure, "message_rejected", false)]
    [InlineData("MailFrom", "530 5.7.0 authentication required", EmailSendStatus.TransientFailure, "auth_failed", true)]
    [InlineData("RcptTo", "530 5.7.0 authentication required", EmailSendStatus.TransientFailure, "auth_failed", true)]
    [InlineData("Data", "530 5.7.0 authentication required", EmailSendStatus.TransientFailure, "auth_failed", true)]
    [InlineData("AfterData", "530 5.7.0 authentication required", EmailSendStatus.TransientFailure, "auth_failed", true)]
    public async Task A5_an_answer_reported_as_an_interruption_is_passed_on_exactly(string stage, string reply, EmailSendStatus status, string code, bool unavailable)
    {
        var interrupted = SendOutcome.Interrupted(Definite(status, code, unavailable));
        Assert.Equal((EmailSendStatus.TransientFailure, "submission_interrupted", false, true), (interrupted.Status, interrupted.Code, interrupted.ServerUnavailable, interrupted.DefinitelyNotAccepted));

        await AssertAnswerAsync(stage, reply, interrupted);
    }

    private static SendOutcome Definite(EmailSendStatus status, string code, bool unavailable) =>
        status == EmailSendStatus.PermanentFailure ? SendOutcome.Permanent(code) : SendOutcome.Transient(code, unavailable, definitelyNotAccepted: true);

    private async Task AssertAnswerAsync(string stage, string reply, SendOutcome expected)
    {
        foreach (var script in Scripts(stage, SmtpReply.Of(reply)))
        {
            await using var server = ScriptedSmtpServer.Start(script);

            Assert.Equal(expected, await Sender(Plain(server.Port)).SendAsync(Message(), Ct));

            await server.SettledAsync();
            Assert.Equal(stage == "AfterData" ? 1 : 0, server.MessagesReceived);
            Assert.Empty(server.Verbs.SkipWhile(static v => v != "DATA").Skip(1).Except(stage == "AfterData" ? ["DATA-END", "RSET", "QUIT"] : ["RSET", "QUIT"])); // no content after a refusal
        }
    }

    /// <summary>One stage with one reply, for a plain server and for one that offers PIPELINING, CHUNKING or both.</summary>
    private static IEnumerable<SmtpScript> Scripts(string stage, SmtpReply reply)
    {
        foreach (var extensions in new string[][] { [], ["PIPELINING"], ["CHUNKING"], ["PIPELINING", "CHUNKING"] })
        {
            if (stage == "Data" && extensions.Contains("CHUNKING"))
            {
                continue; // BDAT carries its content at once: there is no answer in between
            }

            var script = new SmtpScript { Extensions = extensions };
            yield return stage switch
            {
                "Greeting" => script with { Greeting = reply },
                "MailFrom" => script with { MailFrom = reply },
                "RcptTo" => script with { RcptTo = reply },
                "Data" => script with { Data = reply },
                _ => script with { AfterData = reply },
            };
        }
    }

    [Theory]
    [InlineData("Recipient", 451, EmailSendStatus.TransientFailure, "smtp_4xx")]
    [InlineData("Recipient", 550, EmailSendStatus.PermanentFailure, "recipient_rejected")]
    [InlineData("Sender", 451, EmailSendStatus.TransientFailure, "sender_rejected")]
    public async Task A5_real_server_rejections_through_mailpit_chaos(string stage, int code, EmailSendStatus status, string expected)
    {
        await mailpit.SetChaosAsync(stage, code);

        var outcome = await Sender(Plain(mailpit.Port)).SendAsync(Message(), Ct);

        Assert.Equal(status, outcome.Status);
        Assert.Equal(expected, outcome.Code);
        Assert.Equal(status == EmailSendStatus.TransientFailure, outcome.DefinitelyNotAccepted);
        Assert.Empty(await mailpit.MessagesAsync());
    }

    [Fact]
    public async Task A6_rejected_authentication_is_transient_and_marks_the_server_unavailable()
    {
        using var ca = TestCertificateAuthority.Create();
        await using var server = ScriptedSmtpServer.Start(
            new SmtpScript { ImplicitTls = true, OfferAuth = true, Auth = SmtpReply.Of($"535 5.7.8 {SentinelText} bad credentials") }, ca.Server);
        var options = Tls(server.Port, SmtpSecurity.SslOnConnect, ca.RootPemPath);
        options.UserName = "relay-user";
        options.Password = $"{SentinelPassword}"; // synthetic sentinel; the hygiene scanner treats a bare identifier as a literal

        var outcome = await Sender(options).SendAsync(Message(), Ct);

        Assert.Equal(SendOutcome.Transient("auth_failed", serverUnavailable: true, definitelyNotAccepted: true), outcome);
        Assert.DoesNotContain("MAIL", server.Verbs);
    }

    [Fact]
    public async Task A7_a_stall_after_data_ends_as_interrupted_within_the_timeout()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { AfterData = SmtpReply.Stalls });
        var clock = Stopwatch.StartNew();

        var outcome = await Sender(Plain(server.Port, timeoutSeconds: 2)).SendAsync(Message(), Ct);

        Assert.Equal(SendOutcome.Transient("submission_interrupted"), outcome);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A8_a_drop_before_the_250_is_interrupted()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { AfterData = SmtpReply.Drops });

        Assert.Equal(SendOutcome.Transient("submission_interrupted"), await Sender(Plain(server.Port)).SendAsync(Message(), Ct));
        Assert.Equal(1, server.MessagesReceived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A9_a_failure_after_the_250_is_still_accepted(bool stallOnQuit)
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { Quit = stallOnQuit ? SmtpReply.Stalls : SmtpReply.Drops });

        Assert.Equal(SendOutcome.Accepted, await Sender(Plain(server.Port, timeoutSeconds: 2)).SendAsync(Message(), Ct));
        Assert.Equal(1, server.MessagesReceived);
    }

    /// <summary>N01 PR 1 security review: after the 250 a server that never answers QUIT holds the caller for seconds, not for the configured operation timeout (up to
    /// 60 s): the job runtime gives an executor its limit plus 30 s.</summary>
    [Fact]
    public async Task A9_a_stalled_quit_is_not_waited_for_whatever_the_timeout_is()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { Quit = SmtpReply.Stalls });
        var clock = Stopwatch.StartNew();

        Assert.Equal(SendOutcome.Accepted, await Sender(Plain(server.Port, timeoutSeconds: 60)).SendAsync(Message(), Ct));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
        Assert.Contains("QUIT", server.Verbs);
    }

    /// <summary>N01 PR 1 security review: the caller's token, which is the job runtime's limit for one provider call, ends a stall at every stage, also when the operation timeout
    /// is far longer. With the bounded QUIT (A9) an executor returns well within its limit plus the runtime's 30 s.</summary>
    [Theory]
    [InlineData("Tls", "tls_failed", true, true)]
    [InlineData("Greeting", "connection_failed", true, true)]
    [InlineData("Auth", "auth_failed", true, true)]
    [InlineData("MailFrom", "submission_interrupted", false, true)]
    [InlineData("RcptTo", "submission_interrupted", false, true)]
    [InlineData("Data", "submission_interrupted", false, false)]
    [InlineData("AfterData", "submission_interrupted", false, false)]
    public async Task A10_the_callers_limit_ends_a_stall_at_every_stage_whatever_the_timeout_is(string stage, string code, bool unavailable, bool definite)
    {
        using var ca = TestCertificateAuthority.Create();
        var script = stage switch
        {
            "Tls" or "Greeting" => new SmtpScript { Greeting = SmtpReply.Stalls }, // "Tls": the client waits for the handshake
            "Auth" => new SmtpScript { ImplicitTls = true, OfferAuth = true, Auth = SmtpReply.Stalls },
            "MailFrom" => new SmtpScript { MailFrom = SmtpReply.Stalls },
            "RcptTo" => new SmtpScript { RcptTo = SmtpReply.Stalls },
            "Data" => new SmtpScript { Data = SmtpReply.Stalls },
            _ => new SmtpScript { AfterData = SmtpReply.Stalls },
        };
        await using var server = ScriptedSmtpServer.Start(script, script.ImplicitTls ? ca.Server : null);
        var options = stage is "Tls" or "Auth" ? Tls(server.Port, SmtpSecurity.SslOnConnect, ca.RootPemPath) : Plain(server.Port);
        options.TimeoutSeconds = 60;
        if (stage == "Auth")
        {
            options.UserName = "relay-user";
            options.Password = $"{SentinelPassword}"; // synthetic sentinel; the hygiene scanner treats a bare identifier as a literal
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var clock = Stopwatch.StartNew();

        Assert.Equal(SendOutcome.Transient(code, unavailable, definite), await Sender(options).SendAsync(Message(), limit.Token));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task A10_cancellation_before_connect_opens_no_connection_and_mid_data_is_interrupted()
    {
        await using (var server = ScriptedSmtpServer.Start(new SmtpScript()))
        {
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            var outcome = await Sender(Plain(server.Port)).SendAsync(Message(), cancelled.Token);

            Assert.Equal(SendOutcome.Transient("connection_failed", serverUnavailable: true, definitelyNotAccepted: true), outcome);
            await Task.Delay(200, Ct);
            Assert.Equal(0, server.Connections);
        }

        await using (var server = ScriptedSmtpServer.Start(new SmtpScript { AfterData = SmtpReply.Stalls }))
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var outcome = await Sender(Plain(server.Port, timeoutSeconds: 30)).SendAsync(Message(), budget.Token);

            Assert.Equal(SendOutcome.Transient("submission_interrupted"), outcome);
            Assert.Equal(1, server.MessagesReceived);
        }
    }

    [Fact]
    public async Task A11_a_message_over_the_size_limit_is_permanent_before_any_connection()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript());
        var options = Plain(server.Port);
        options.MaxMessageBytes = 4096;

        var outcome = await Sender(options).SendAsync(Message(html: new string('x', 8192)), Ct);

        Assert.Equal(SendOutcome.Permanent("message_too_large"), outcome);
        Assert.Equal(0, server.Connections);
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("Someone <someone@example.test>")]
    [InlineData("a@b@example.test")]
    [InlineData("")]
    [InlineData("x@[127.0.0.1]")] // a domain literal: the signup would choose the server the SMTP relay delivers to
    [InlineData("x@[IPv6:::1]")]
    [InlineData("postmaster")]    // no domain: a mailbox of the SMTP server itself
    [InlineData("user@localhost")] // a single label
    public async Task A12_an_invalid_recipient_is_permanent_before_any_connection(string to)
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript());

        Assert.Equal(SendOutcome.Permanent("recipient_invalid"), await Sender(Plain(server.Port)).SendAsync(Message(to: to), Ct));
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public async Task A13_an_unexpected_failure_in_the_send_stage_is_interrupted()
    {
        // A malformed reply after DATA: MailKit fails with a protocol error the classification does not list.
        await using var server = ScriptedSmtpServer.Start(new SmtpScript { AfterData = SmtpReply.Of("garbage without a status code") });

        Assert.Equal(SendOutcome.Transient("submission_interrupted"), await Sender(Plain(server.Port, timeoutSeconds: 2)).SendAsync(Message(), Ct));
    }

    /// <summary>
    /// T9 and T10 (Amendment A13): where the server cannot have the message, the outcome says so; from the moment it accepted the recipient, an interruption is uncertain, also
    /// when no content was sent yet. The same with PIPELINING and CHUNKING, where the client sends several commands at once and content without DATA.
    /// </summary>
    [Theory]
    [InlineData("Greeting", "stall", "connection_failed", true, true)]
    [InlineData("Greeting", "drop", "connection_failed", true, true)]
    [InlineData("MailFrom", "stall", "submission_interrupted", false, true)]
    [InlineData("MailFrom", "drop", "submission_interrupted", false, true)]
    [InlineData("MailFrom", "garbage", "submission_interrupted", false, true)]
    [InlineData("RcptTo", "stall", "submission_interrupted", false, true)]
    [InlineData("RcptTo", "drop", "submission_interrupted", false, true)]
    [InlineData("RcptTo", "garbage", "submission_interrupted", false, true)]
    [InlineData("Data", "stall", "submission_interrupted", false, false)]
    [InlineData("Data", "drop", "submission_interrupted", false, false)]
    [InlineData("AfterData", "stall", "submission_interrupted", false, false)]
    [InlineData("AfterData", "drop", "submission_interrupted", false, false)]
    [InlineData("AfterData", "garbage", "submission_interrupted", false, false)]
    public async Task A17_only_what_the_server_cannot_have_accepted_is_marked(string stage, string fault, string code, bool unavailable, bool definite)
    {
        var reply = fault switch { "stall" => SmtpReply.Stalls, "drop" => SmtpReply.Drops, _ => SmtpReply.Of("garbage without a status code") };
        foreach (var script in Scripts(stage, reply))
        {
            await using var server = ScriptedSmtpServer.Start(script);

            var outcome = await Sender(Plain(server.Port, timeoutSeconds: 1)).SendAsync(Message(), Ct);

            await server.SettledAsync();
            Assert.Equal(SendOutcome.Transient(code, unavailable, definite), outcome);
            Assert.Equal(stage == "AfterData" ? 1 : 0, server.MessagesReceived);
            if (definite)
            {
                Assert.DoesNotContain(server.Verbs, static v => v is "DATA" or "BDAT"); // the proof behind the mark: also nothing sent ahead of an answer
            }
        }
    }

    /// <summary>The fail-safe default: a sender that does not say so reports an uncertain submission.</summary>
    [Fact]
    public void A17_the_mark_is_off_by_default()
    {
        Assert.False(SendOutcome.Transient("anything").DefinitelyNotAccepted);
        Assert.False(SendOutcome.Transient("connection_failed", serverUnavailable: true).DefinitelyNotAccepted);
        Assert.False(new SendOutcome(EmailSendStatus.TransientFailure, "anything", ServerUnavailable: false).DefinitelyNotAccepted);
        Assert.False(SendOutcome.Accepted.DefinitelyNotAccepted);
    }

    [Fact]
    public async Task A14_no_server_text_or_address_reaches_the_outcome_or_the_logs()
    {
        var reply = $"550 5.1.1 <{SentinelAddress}> {SentinelText}";
        foreach (var script in new[] { new SmtpScript { RcptTo = SmtpReply.Of(reply) }, new SmtpScript { AfterData = SmtpReply.Of(reply) },
                     new SmtpScript { MailFrom = SmtpReply.Of(reply) }, new SmtpScript { Greeting = SmtpReply.Of("421 " + SentinelText) },
                     new SmtpScript { Quit = SmtpReply.Drops } })
        {
            await using var server = ScriptedSmtpServer.Start(script);
            var outcome = await Sender(Plain(server.Port)).SendAsync(Message(to: Recipient), Ct);

            foreach (var text in new[] { outcome.Code, outcome.ToString() })
            {
                Assert.DoesNotContain(SentinelAddress, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(SentinelText, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Recipient, text, StringComparison.OrdinalIgnoreCase);
            }
        }

    }

    [Fact]
    public async Task A16_a_message_the_library_cannot_compose_is_permanent_and_opens_no_connection()
    {
        await using var server = ScriptedSmtpServer.Start(new SmtpScript());
        var broken = Message() with { Subject = null! };

        Assert.Equal(SendOutcome.Permanent("message_invalid"), await Sender(Plain(server.Port)).SendAsync(broken, Ct));
        Assert.Equal(0, server.Connections);
        Assert.Single(_logs.Of(43013));
    }
}
