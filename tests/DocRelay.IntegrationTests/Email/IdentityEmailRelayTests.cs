using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.Identity.Infrastructure.Outbound;
using DocRelay.Identity.Infrastructure.Outbound.Delivery;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DocRelay.IntegrationTests.Email;

/// <summary>
/// The Identity email relay on real PostgreSQL with the real mailer and control roles (ADR-015 §3, §8, Amendment A7;
/// matrix R1–R21 and L1). Rows are queued as <c>docrelay_control</c> with payloads protected by the API-mode protector;
/// the relay reads the same key directory in its read-only relay mode. Senders are Mailpit (R1), a refusing port (R13)
/// or a recording sender (everything that needs a scripted outcome, a gate or a concurrency detector). Every test ends
/// with the L1 redaction check over every captured event.
/// </summary>
public sealed class IdentityEmailRelayTests(PostgresFixture fixture, MailpitFixture mailpit) : IClassFixture<MailpitFixture>, IAsyncLifetime
{
    private static readonly Uri Origin = new("https://portal.example.test");
    private readonly EventCapture _logs = new();
    private readonly List<string> _secrets = [];
    private IsolatedDatabase db = null!;
    private MailerDataSource _mailer = null!;
    private OutboundMessageQueue _queue = null!;
    private string _keys = null!;
    private OutboundMessageProtector _api = null!;
    private ILoggerFactory _factory = null!;
    private Guid _user;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(IdentityEmailRelayTests));
        _mailer = MailerDataSource.Create(db.MailerConnectionString);
        _queue = new OutboundMessageQueue(_mailer);
        _keys = Directory.CreateTempSubdirectory("docrelay-relay-keys-").FullName;
        _api = new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = _keys }));
        _factory = LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        _user = Guid.CreateVersion7();
        await Admin.ExecAsync(db, """
            INSERT INTO identity.users (id, user_name, normalized_user_name, email, normalized_email, security_stamp, concurrency_stamp,
                                        phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, locale, time_zone)
            VALUES ($1, $2, upper($2), $2, upper($2), 's0', 'c0', false, false, true, 0, 'en', 'UTC')
            """, _user, $"relay-{_user:N}@example.test");
        await mailpit.ClearAsync();
    }

    public async ValueTask DisposeAsync()
    {
        // L1: no token, recipient, link or fragment in any message, field or exception of any category, at any level.
        foreach (var line in _logs.Lines)
        {
            foreach (var secret in _secrets.Concat(["verify-email", "#token", "@example.test", "portal.example.test"]))
            {
                Assert.DoesNotContain(secret, line, StringComparison.OrdinalIgnoreCase);
            }
        }

        _factory.Dispose();
        await _mailer.DisposeAsync();
        await TestCleanup.DisposeAllAsync(db);
        Directory.Delete(_keys, recursive: true);
    }

    private static IdentityEmailRelayOptions Fast(TimeSpan? lease = null, TimeSpan? minimumValidity = null, int perCycle = 20) => new()
    {
        PortalOrigin = Origin.ToString(),
        Lease = lease ?? TimeSpan.FromSeconds(30),
        SubmissionBudget = TimeSpan.FromSeconds(lease is null ? 10 : 1),
        StatementAllowance = TimeSpan.FromMilliseconds(200),
        MinimumRemainingValidity = minimumValidity ?? TimeSpan.FromMinutes(5),
        MaxMessagesPerCycle = perCycle,
        PollInterval = TimeSpan.FromMilliseconds(50),
        UnavailablePause = TimeSpan.FromSeconds(1),
        UnavailablePauseCap = TimeSpan.FromSeconds(8),
    };

    private OutboundMessageProtector Ring(string? directory = null, TimeSpan? recheck = null) =>
        OutboundMessageProtector.ForRelay(new OutboundProtectionOptions { KeyDirectory = directory ?? _keys }, recheck ?? TimeSpan.FromMinutes(1));

    private IdentityEmailRelay Relay(IEmailSender sender, IdentityEmailRelayOptions? options = null, IOutboundMessageQueue? queue = null,
        OutboundMessageProtector? ring = null) => new(
        sender, queue ?? _queue, new OutboundPayloadReader(ring ?? Ring()), new VerificationEmailComposer(Origin), options ?? Fast(), [],
        _factory.CreateLogger<IdentityEmailRelay>());

    private Task<DateTimeOffset> DbNowAsync() => Admin.ScalarAsync<DateTimeOffset>(db, "SELECT now()");

    private static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48));

    /// <summary>A queued row exactly as the producer writes it (unless a test bends the binding or the payload).</summary>
    private async Task<(Guid Id, string Token)> QueueAsync(TimeSpan? expiresIn = null, string recipient = "person@example.test", string locale = "en",
        int maxAttempts = 8, int keyVersion = OutboundMessageProtector.PayloadVersion, Func<OutboundBinding, OutboundBinding>? bindAs = null,
        byte[]? payload = null, OutboundMessageProtector? protector = null)
    {
        var id = Guid.CreateVersion7();
        var token = NewToken();
        _secrets.Add(token);
        _secrets.Add(recipient);
        var expires = DateTimeOffset.FromUnixTimeMilliseconds((await DbNowAsync() + (expiresIn ?? TimeSpan.FromDays(1))).ToUnixTimeMilliseconds());
        var binding = new OutboundBinding(id, OutboundMessageKinds.EmailVerification, recipient, locale, expires);
        var bytes = payload ?? (protector ?? _api).Protect(bindAs?.Invoke(binding) ?? binding, new OutboundPayload(token, _user));

        await using var connection = new NpgsqlConnection(db.ControlConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.user_id', $1, true)", connection, transaction))
        {
            scope.Parameters.Add(new NpgsqlParameter { Value = _user.ToString() });
            await scope.ExecuteNonQueryAsync(Ct);
        }

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO identity.outbound_messages (id, user_id, kind, recipient_email, locale, payload, key_version, status, attempt_count,
                                                    max_attempts, available_at, expires_at)
            VALUES ($1, $2, 'email_verification', $3, $4, $5, $6, 'queued', 0, $7, now(), $8)
            """, connection, transaction))
        {
            foreach (var value in new object[] { id, _user, recipient, locale, bytes, keyVersion, maxAttempts, expires })
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            await insert.ExecuteNonQueryAsync(Ct);
        }

        await transaction.CommitAsync(Ct);
        return (id, token);
    }

    private async Task<(string Status, int Attempts, string? Code, DateTimeOffset AvailableAt)> RowAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT status, attempt_count, last_error_code, available_at FROM identity.outbound_messages WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3));
    }

    private async Task WaitForLeaseToPassAsync(Guid id)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await Admin.ScalarAsync<bool>(db, "SELECT lease_until IS NULL OR now() > lease_until FROM identity.outbound_messages WHERE id = $1", id))
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Fail("The lease did not pass in time.");
    }

    private SmtpEmailSender Smtp(int port) => new(new SmtpOptions
    {
        Host = "127.0.0.1",
        Port = port,
        Security = SmtpSecurity.None,
        AllowUnencryptedLoopback = true,
        FromAddress = "no-reply@docrelay.example.test",
        MessageIdDomain = "docrelay.example.test",
        TimeoutSeconds = 5,
    }, _factory.CreateLogger<SmtpEmailSender>());

    [Fact]
    public async Task R1_a_queued_row_is_delivered_once_through_smtp_in_its_locale_with_the_link_and_marked_sent()
    {
        var en = await QueueAsync(recipient: "english@example.test", locale: "en");
        var tr = await QueueAsync(recipient: "turkish@example.test", locale: "tr");

        var report = await Relay(Smtp(mailpit.Port)).RunOnceAsync(Ct);

        Assert.Equal((2, 2, 0, 0), (report.Claimed, report.Accepted, report.Retried, report.DeadLettered));
        var messages = await mailpit.WaitForMessagesAsync(2);
        Assert.Equal(2, messages.Count);
        foreach (var (row, locale, address, subject) in new[]
                 {
                     (en, "en", "english@example.test", "Confirm your email address for DocRelay"),
                     (tr, "tr", "turkish@example.test", "DocRelay için e-posta adresinizi doğrulayın"),
                 })
        {
            var message = Assert.Single(messages, m => m.To[0].Address == address);
            Assert.Equal(subject, message.Subject);
            Assert.Equal($"{row.Id:D}@docrelay.example.test", message.MessageId);
            var body = (await mailpit.BodyAsync(message.Id))!;
            var link = $"https://portal.example.test/{locale}/verify-email#token={row.Token}";
            Assert.Contains(link, body.Text, StringComparison.Ordinal);
            Assert.Contains($"href=\"{link}\"", body.Html, StringComparison.Ordinal);
            Assert.Equal(("sent", 1), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts));
        }

        Assert.Equal(0, (await Relay(Smtp(mailpit.Port)).RunOnceAsync(Ct)).Claimed);
        Assert.Equal(2, (await mailpit.MessagesAsync()).Count);
    }

    [Fact]
    public async Task R2_a_payload_that_does_not_match_its_row_is_never_sent_and_dead_letters()
    {
        var donor = await QueueAsync(recipient: "donor@example.test");
        var donorPayload = await Admin.ScalarAsync<byte[]>(db, "SELECT payload FROM identity.outbound_messages WHERE id = $1", donor.Id);
        await Admin.ExecAsync(db, "UPDATE identity.outbound_messages SET status = 'dead' WHERE id = $1", donor.Id);

        var bent = new List<Guid>
        {
            (await QueueAsync(payload: donorPayload)).Id, // copied from another row
            (await QueueAsync(bindAs: b => b with { RecipientEmail = "other@example.test" })).Id,
            (await QueueAsync(locale: "en", bindAs: b => b with { Locale = "tr" })).Id,
            (await QueueAsync(bindAs: b => b with { ExpiresAt = b.ExpiresAt.AddMilliseconds(1) })).Id,
            (await QueueAsync(bindAs: b => b with { Kind = "password_reset" })).Id,
            (await QueueAsync(payload: [0x09, 0xF0, 0xC9, 0xF0, 1, 2, 3])).Id, // a header fragment only
            (await QueueAsync(payload: RandomNumberGenerator.GetBytes(80))).Id,
        };
        var valid = await QueueAsync();
        var sender = new RecordingSender();

        var report = await Relay(sender).RunOnceAsync(Ct);

        Assert.Equal((bent.Count + 1, 1, bent.Count), (report.Claimed, report.Accepted, report.DeadLettered));
        Assert.Equal(valid.Id, Assert.Single(sender.Sent).CorrelationId);
        foreach (var id in bent)
        {
            Assert.Equal(("dead", "payload_invalid"), ((await RowAsync(id)).Status, (await RowAsync(id)).Code));
        }
    }

    [Fact]
    public async Task R3_an_empty_worker_key_directory_is_not_ready_claims_nothing_and_creates_no_key()
    {
        var row = await QueueAsync();
        var empty = Directory.CreateTempSubdirectory("docrelay-relay-empty-").FullName;
        try
        {
            var sender = new RecordingSender();
            var report = await Relay(sender, ring: Ring(empty)).RunOnceAsync(Ct);

            Assert.Equal("key_ring_unavailable", report.NotReady);
            Assert.Equal(0, report.Claimed);
            Assert.Equal(("queued", 0), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts));
            Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
            Assert.Empty(sender.Sent);

            var missing = Path.Combine(empty, "absent");
            Assert.Equal("key_ring_unavailable", (await Relay(sender, ring: Ring(missing)).RunOnceAsync(Ct)).NotReady);
            Assert.False(Directory.Exists(missing));
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public async Task R3_a_ready_ring_without_the_payload_key_retries_with_the_attempt_consumed_and_never_dead_letters_it_early()
    {
        var other = Directory.CreateTempSubdirectory("docrelay-relay-other-").FullName;
        try
        {
            var otherApi = new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = other }));
            _ = otherApi.Protect(new OutboundBinding(Guid.CreateVersion7(), OutboundMessageKinds.EmailVerification, "x@example.test", "en",
                DateTimeOffset.UtcNow.AddDays(1)), new OutboundPayload(NewToken(), _user)); // the other ring gets its own key
            var row = await QueueAsync();
            var sender = new RecordingSender();

            var report = await Relay(sender, ring: Ring(other)).RunOnceAsync(Ct);

            Assert.Equal((1, 1, 0), (report.Claimed, report.Retried, report.DeadLettered));
            Assert.Null(report.NotReady); // the forced check found the ring usable
            Assert.Equal(("queued", 1, "key_unavailable"), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts, (await RowAsync(row.Id)).Code));
            Assert.Empty(sender.Sent);
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public async Task R4_a_relay_started_before_the_api_created_the_first_key_becomes_ready_without_dead_letters()
    {
        var fresh = Directory.CreateTempSubdirectory("docrelay-relay-race-").FullName;
        try
        {
            var sender = new RecordingSender();
            var relay = Relay(sender, ring: Ring(fresh, TimeSpan.FromMilliseconds(100)));
            Assert.Equal("key_ring_unavailable", (await relay.RunOnceAsync(Ct)).NotReady);
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh)); // the relay generated nothing

            var api = new OutboundMessageProtector(Options.Create(new OutboundProtectionOptions { KeyDirectory = fresh }));
            var row = await QueueAsync(protector: api); // the API creates the first key now
            await Task.Delay(250, Ct);

            var report = await relay.RunOnceAsync(Ct);
            Assert.Equal((1, 1, 0), (report.Claimed, report.Accepted, report.DeadLettered));
            Assert.Equal("sent", (await RowAsync(row.Id)).Status);
        }
        finally
        {
            Directory.Delete(fresh, recursive: true);
        }
    }

    [Fact]
    public async Task R5_a_row_with_less_than_the_minimum_validity_left_dead_letters_without_any_submission()
    {
        var row = await QueueAsync(expiresIn: TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        var sender = new RecordingSender();

        var report = await Relay(sender).RunOnceAsync(Ct);

        Assert.Equal(1, report.DeadLettered);
        Assert.Equal(("dead", "expired"), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Code));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task R6_the_validity_estimate_counts_the_time_since_before_the_claim()
    {
        var row = await QueueAsync(expiresIn: TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(2));
        var sender = new RecordingSender();
        var slow = new FaultyQueue(_queue) { ClaimResultDelay = TimeSpan.FromSeconds(3) };

        await Relay(sender, queue: slow).RunOnceAsync(Ct);

        Assert.Equal(("dead", "expired"), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Code));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task R7_a_row_that_expires_during_submission_is_sent_once_its_completion_is_not_recorded_and_it_is_never_resent()
    {
        var row = await QueueAsync(expiresIn: TimeSpan.FromSeconds(3));
        var sender = new RecordingSender { Delay = TimeSpan.FromSeconds(4) };
        var relay = Relay(sender, Fast(minimumValidity: TimeSpan.Zero));

        var report = await relay.RunOnceAsync(Ct);

        Assert.Equal((1, 0, 1), (report.Claimed, report.Accepted, report.Unconfirmed));
        Assert.Single(_logs.Of(43009));
        Assert.Equal("sending", (await RowAsync(row.Id)).Status); // expired: invisible to the mailer, never re-claimed
        Assert.Equal(0, (await relay.RunOnceAsync(Ct)).Claimed);
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task R8_two_relays_competing_for_the_same_rows_send_each_exactly_once()
    {
        var rows = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            rows.Add((await QueueAsync(recipient: $"r{i}@example.test")).Id);
        }

        var sender = new RecordingSender { Delay = TimeSpan.FromMilliseconds(40) };
        await using var secondSource = MailerDataSource.Create(db.MailerConnectionString);
        var first = Relay(sender);
        var second = Relay(sender, queue: new OutboundMessageQueue(secondSource));

        var reports = await Task.WhenAll(first.RunOnceAsync(Ct), second.RunOnceAsync(Ct));

        Assert.Equal(12, reports.Sum(static r => r.Accepted));
        Assert.True(reports.All(static r => r.Claimed > 0), "both relays took part");
        Assert.Equal(rows.Order(), sender.Sent.Select(static m => m.CorrelationId).Order());
        foreach (var id in rows)
        {
            Assert.Equal(("sent", 1), ((await RowAsync(id)).Status, (await RowAsync(id)).Attempts));
        }
    }

    [Fact]
    public async Task R9_a_relay_held_past_its_lease_is_fenced_out_after_another_relay_takes_over()
    {
        var row = await QueueAsync();
        var stalled = new RecordingSender { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var options = Fast(lease: TimeSpan.FromSeconds(2));
        var first = Relay(stalled, options).RunOnceAsync(Ct); // a stalled or killed Worker: still submitting

        Assert.True(await stalled.Started.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await WaitForLeaseToPassAsync(row.Id);
        var healthy = new RecordingSender();
        var takeover = await Relay(healthy, options).RunOnceAsync(Ct);
        Assert.Equal((1, 1), (takeover.Claimed, takeover.Accepted));

        stalled.Gate.SetResult();
        var late = await first;

        Assert.Equal((0, 1), (late.Accepted, late.Unconfirmed));
        Assert.Single(_logs.Of(43008));
        Assert.Equal(Assert.Single(stalled.Sent).CorrelationId, Assert.Single(healthy.Sent).CorrelationId); // one Message-ID
        Assert.Equal(("sent", 2), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts));
    }

    [Fact]
    public async Task R10_a_failing_completion_after_acceptance_is_not_repeated_at_once_and_resends_once_after_the_lease()
    {
        var row = await QueueAsync();
        var sender = new RecordingSender();
        var faulty = new FaultyQueue(_queue) { ThrowOnComplete = true };
        var relay = Relay(sender, Fast(lease: TimeSpan.FromSeconds(2)), faulty);

        await Assert.ThrowsAsync<TimeoutException>(() => relay.RunOnceAsync(Ct));
        Assert.Equal(0, (await relay.RunOnceAsync(Ct)).Claimed); // no immediate repeat: the lease still holds
        Assert.Single(sender.Sent);

        await WaitForLeaseToPassAsync(row.Id);
        Assert.Equal(1, (await relay.RunOnceAsync(Ct)).Accepted);
        Assert.Equal(2, sender.Sent.Count); // exactly one duplicate, the bounded and accepted risk
        Assert.Equal(("sent", 2), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts));
    }

    [Fact]
    public async Task R11_an_ambiguous_claim_sends_nothing_and_the_row_is_reclaimed_after_its_lease_with_the_attempt_consumed()
    {
        var row = await QueueAsync();
        var sender = new RecordingSender();
        var faulty = new FaultyQueue(_queue) { ThrowAfterClaim = true };
        var relay = Relay(sender, Fast(lease: TimeSpan.FromSeconds(2)), faulty);

        await Assert.ThrowsAsync<TimeoutException>(() => relay.RunOnceAsync(Ct));
        Assert.Empty(sender.Sent);
        Assert.Equal(0, (await relay.RunOnceAsync(Ct)).Claimed);

        await WaitForLeaseToPassAsync(row.Id);
        Assert.Equal(1, (await relay.RunOnceAsync(Ct)).Accepted);
        Assert.Single(sender.Sent);
        Assert.Equal(("sent", 2), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts));
    }

    [Fact]
    public async Task R12_transient_failures_retry_within_the_backoff_bounds_and_the_last_attempt_dead_letters()
    {
        var retried = await QueueAsync(recipient: "retry@example.test");
        var last = await QueueAsync(recipient: "last@example.test", maxAttempts: 1);
        var sender = new RecordingSender((_, _) => SendOutcome.Transient("smtp_4xx"));
        var before = await DbNowAsync();

        var report = await Relay(sender).RunOnceAsync(Ct);

        Assert.Equal((2, 1, 1), (report.Claimed, report.Retried, report.DeadLettered));
        var row = await RowAsync(retried.Id);
        Assert.Equal(("queued", 1, "smtp_4xx"), (row.Status, row.Attempts, row.Code));
        Assert.InRange(row.AvailableAt, before, await DbNowAsync() + TimeSpan.FromMinutes(1)); // attempt 1: [0, base]
        Assert.Equal(("dead", 1, "smtp_4xx"), ((await RowAsync(last.Id)).Status, (await RowAsync(last.Id)).Attempts, (await RowAsync(last.Id)).Code));
    }

    [Fact]
    public async Task R13_a_refused_connection_consumes_one_attempt_and_stops_the_cycle()
    {
        var rows = new[] { await QueueAsync(recipient: "a@example.test"), await QueueAsync(recipient: "b@example.test"), await QueueAsync(recipient: "c@example.test") };

        var report = await Relay(Smtp(ClosedPort())).RunOnceAsync(Ct);

        Assert.Equal((1, 1, true), (report.Claimed, report.Retried, report.ServerUnavailable));
        Assert.Equal(("queued", 1, "connection_failed"), ((await RowAsync(rows[0].Id)).Status, (await RowAsync(rows[0].Id)).Attempts, (await RowAsync(rows[0].Id)).Code));
        Assert.Equal(0, (await RowAsync(rows[1].Id)).Attempts);
    }

    [Fact]
    public async Task R13_the_worker_service_pauses_after_an_unavailable_server_and_doubles_the_pause()
    {
        var rows = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            rows.Add((await QueueAsync(recipient: $"p{i}@example.test")).Id);
        }

        var options = Fast();
        var service = new DocRelay.Worker.IdentityEmailRelayService(Relay(Smtp(ClosedPort()), options), options,
            _factory.CreateLogger<DocRelay.Worker.IdentityEmailRelayService>());
        await service.StartAsync(Ct);
        await Task.Delay(TimeSpan.FromSeconds(3.5), Ct); // claims at about 0 s, 1 s (pause 1 s) and 3 s (pause 2 s)
        await service.StopAsync(Ct);

        var attempts = await Admin.ScalarAsync<long>(db, "SELECT sum(attempt_count) FROM identity.outbound_messages");
        // Claims at about 0 s, 1 s and 3 s; a slow start may leave only one or two. Without the pause, the 50 ms poll would
        // have claimed every row within the first second.
        Assert.InRange(attempts, 1, 3);
    }

    [Fact]
    public async Task R14_a_permanent_rejection_dead_letters_after_one_attempt()
    {
        var row = await QueueAsync();

        await Relay(new RecordingSender((_, _) => SendOutcome.Permanent("recipient_rejected"))).RunOnceAsync(Ct);

        Assert.Equal(("dead", 1, "recipient_rejected"), ((await RowAsync(row.Id)).Status, (await RowAsync(row.Id)).Attempts, (await RowAsync(row.Id)).Code));
    }

    [Fact]
    public async Task R16_shutdown_starts_no_new_claim_and_lets_the_submission_in_flight_finish()
    {
        var rows = new[] { await QueueAsync(recipient: "s1@example.test"), await QueueAsync(recipient: "s2@example.test") };
        var sender = new RecordingSender { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), HonorCancellation = true };
        using var stopping = new CancellationTokenSource();

        var cycle = Relay(sender).RunOnceAsync(stopping.Token);
        Assert.True(await sender.Started.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await stopping.CancelAsync();
        await Task.Delay(200, Ct); // a submission linked to the stopping token would be interrupted now
        sender.Gate.SetResult();
        var report = await cycle;

        Assert.Equal((1, 1), (report.Claimed, report.Accepted));
        Assert.Equal("sent", (await RowAsync(rows[0].Id)).Status);
        Assert.Equal(("queued", 0), ((await RowAsync(rows[1].Id)).Status, (await RowAsync(rows[1].Id)).Attempts));

        // Already stopping before the cycle: nothing is claimed.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Relay(new RecordingSender()).RunOnceAsync(stopping.Token));
        Assert.Equal(0, (await RowAsync(rows[1].Id)).Attempts);
    }

    [Fact]
    public async Task R17_a_disabled_sender_claims_and_sweeps_nothing_and_the_service_reports_it_once()
    {
        await QueueAsync(maxAttempts: 1);
        var exhausted = (await _queue.ClaimAsync(IdentityEmailRelay.SupportedKinds, TimeSpan.FromSeconds(1), Ct))!;
        await WaitForLeaseToPassAsync(exhausted.Id);
        var queued = await QueueAsync();
        var before = await RowAsync(queued.Id);
        var disabled = new DisabledEmailSender(EmailServiceCollectionExtensions.NotConfigured);
        var options = Fast();

        var report = await Relay(disabled).RunOnceAsync(Ct);

        Assert.Equal("sender_disabled (not_configured)", report.NotReady);
        Assert.Equal((0, 0), (report.Claimed, report.Swept));
        Assert.Equal(before, await RowAsync(queued.Id));
        Assert.Equal("sending", (await RowAsync(exhausted.Id)).Status); // not swept either

        var service = new DocRelay.Worker.IdentityEmailRelayService(Relay(disabled, options), options,
            _factory.CreateLogger<DocRelay.Worker.IdentityEmailRelayService>());
        await service.StartAsync(Ct);
        await Task.Delay(500, Ct);
        await service.StopAsync(Ct);
        Assert.Single(_logs.Of(43001)); // one event, not one per poll
        Assert.Empty(_logs.Of(43002));
    }

    [Fact]
    public async Task R18_invalid_configuration_leaves_the_relay_not_ready_and_names_settings_without_values()
    {
        const string SecretHost = "smtp-sentinel-host.example.test";
        const string SecretValue = "sentinel-secret-value-77ad";
        _secrets.Add(SecretValue);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Email:Smtp:Host"] = SecretHost,
            ["Email:Smtp:Port"] = "0",
            ["Email:Smtp:Security"] = "None",
            ["Email:Smtp:UserName"] = "relay",
            ["Email:Smtp:" + nameof(SmtpOptions.Password)] = SecretValue,
            ["Email:Smtp:FromAddress"] = "no-reply@docrelay.example.test",
            ["Email:Smtp:MessageIdDomain"] = "docrelay.example.test",
            ["ConnectionStrings:DocRelayMailer"] = db.MailerConnectionString,
            ["Identity:OutboundProtection:KeyDirectory"] = _keys,
            ["Identity:EmailDelivery:PortalOrigin"] = "http://portal-sentinel.example.test",
            ["Identity:EmailDelivery:Lease"] = "00:00:10",
        }).Build();
        var services = new ServiceCollection().AddSingleton(_factory).AddLogging();
        services.AddIdentityEmailRelay(configuration, "Development");
        await using var provider = services.BuildServiceProvider();

        var reason = provider.GetRequiredService<IdentityEmailRelay>().NotReadyReason()!;

        Assert.StartsWith("sender_disabled (invalid_configuration: ", reason, StringComparison.Ordinal);
        foreach (var setting in new[] { "Port", "Security" })
        {
            Assert.Contains(setting, reason, StringComparison.Ordinal);
        }

        foreach (var value in new[] { SecretHost, SecretValue, "portal-sentinel", "relay" })
        {
            Assert.DoesNotContain(value, reason, StringComparison.OrdinalIgnoreCase);
        }

        // With a valid sender, the relay's own settings are named instead.
        var relayOnly = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "1025",
            ["Email:Smtp:Security"] = "None",
            ["Email:Smtp:AllowUnencryptedLoopback"] = "true",
            ["Email:Smtp:FromAddress"] = "no-reply@docrelay.example.test",
            ["Email:Smtp:MessageIdDomain"] = "docrelay.example.test",
            ["ConnectionStrings:DocRelayMailer"] = db.MailerConnectionString,
            ["Identity:OutboundProtection:KeyDirectory"] = _keys,
            ["Identity:EmailDelivery:PortalOrigin"] = "http://portal-sentinel.example.test",
            ["Identity:EmailDelivery:Lease"] = "00:00:10",
        }).Build();
        var second = new ServiceCollection().AddSingleton(_factory).AddLogging();
        second.AddIdentityEmailRelay(relayOnly, "Development");
        await using var secondProvider = second.BuildServiceProvider();
        var invalidRelay = secondProvider.GetRequiredService<IdentityEmailRelay>();
        Assert.Equal("relay_configuration_invalid (PortalOrigin, Lease)", invalidRelay.NotReadyReason());
        Assert.Equal(RelayNotReady.InvalidConfiguration, invalidRelay.NotReadyKind());

        // The host writes one Error event naming the settings (throttled), never a value.
        var options = Fast();
        var service = new DocRelay.Worker.IdentityEmailRelayService(provider.GetRequiredService<IdentityEmailRelay>(), options,
            _factory.CreateLogger<DocRelay.Worker.IdentityEmailRelayService>());
        await service.StartAsync(Ct);
        await Task.Delay(400, Ct);
        await service.StopAsync(Ct);
        var logged = Assert.Single(_logs.Of(43002));
        Assert.Equal(LogLevel.Error, logged.Level);
        Assert.Contains("Port", logged.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretHost, logged.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_logs.Of(43001));
    }

    /// <summary>
    /// Owner disposition (ADR-015 A7.5): the approved local setup (plaintext loopback SMTP, an http loopback portal) makes
    /// the relay ready only in Development or Testing. In Production, Staging, an unknown or an empty environment it stays
    /// disabled, naming the settings.
    /// </summary>
    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Preview", false)]
    [InlineData("", false)]
    [InlineData("Development", true)]
    [InlineData("Testing", true)]
    public async Task The_local_plaintext_setup_is_ready_only_in_development_and_testing(string environment, bool ready)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "1025",
            ["Email:Smtp:Security"] = "None",
            ["Email:Smtp:AllowUnencryptedLoopback"] = "true",
            ["Email:Smtp:FromAddress"] = "no-reply@docrelay.example.test",
            ["Email:Smtp:MessageIdDomain"] = "docrelay.example.test",
            ["ConnectionStrings:DocRelayMailer"] = db.MailerConnectionString,
            ["Identity:OutboundProtection:KeyDirectory"] = _keys,
            ["Identity:EmailDelivery:PortalOrigin"] = "http://127.0.0.1:3202",
        }).Build();
        _ = _api.Protect(new OutboundBinding(Guid.CreateVersion7(), OutboundMessageKinds.EmailVerification, "k@example.test", "en",
            DateTimeOffset.UtcNow.AddDays(1)), new OutboundPayload(NewToken(), _user)); // the API's key exists
        var services = new ServiceCollection().AddSingleton(_factory).AddLogging();
        services.AddIdentityEmailRelay(configuration, environment);
        await using var provider = services.BuildServiceProvider();

        var relay = provider.GetRequiredService<IdentityEmailRelay>();

        if (ready)
        {
            Assert.Null(relay.NotReadyReason());
        }
        else
        {
            Assert.Equal("sender_disabled (invalid_configuration: Security)", relay.NotReadyReason());
            Assert.Equal(RelayNotReady.InvalidConfiguration, relay.NotReadyKind());
            var https = new IdentityEmailRelayOptions { PortalOrigin = "http://127.0.0.1:3202" }.Problems(environment);
            Assert.Contains("PortalOrigin", https);
        }
    }

    [Fact]
    public async Task An_adapter_that_throws_counts_the_attempt_and_retries_without_ending_the_cycle()
    {
        var first = await QueueAsync(recipient: "throws@example.test");
        var second = await QueueAsync(recipient: "next@example.test");
        var sender = new ThrowingSender();

        var report = await Relay(sender).RunOnceAsync(Ct);

        Assert.Equal((2, 2), (report.Claimed, report.Retried));
        Assert.Equal(("queued", 1, "sender_failed"), ((await RowAsync(first.Id)).Status, (await RowAsync(first.Id)).Attempts, (await RowAsync(first.Id)).Code));
        Assert.Equal("sender_failed", (await RowAsync(second.Id)).Code);
        Assert.Equal(2, _logs.Of(43014).Count());
    }

    private sealed class ThrowingSender : IEmailSender
    {
        public bool IsConfigured => true;

        public Task<SendOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("adapter contract broken (synthetic)");
    }

    [Fact]
    public async Task R19_unsupported_payload_versions_and_locales_dead_letter_without_decryption_or_submission()
    {
        var oldVersion = await QueueAsync(keyVersion: 1);
        var german = await QueueAsync(locale: "de");
        var sender = new RecordingSender();

        await Relay(sender).RunOnceAsync(Ct);

        Assert.Equal(("dead", "payload_version_unsupported"), ((await RowAsync(oldVersion.Id)).Status, (await RowAsync(oldVersion.Id)).Code));
        Assert.Equal(("dead", "locale_unsupported"), ((await RowAsync(german.Id)).Status, (await RowAsync(german.Id)).Code));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task R20_a_cycle_stops_at_its_bound_and_submits_one_message_at_a_time()
    {
        for (var i = 0; i < 5; i++)
        {
            await QueueAsync(recipient: $"b{i}@example.test");
        }

        var sender = new RecordingSender { Delay = TimeSpan.FromMilliseconds(30) };
        var relay = Relay(sender, Fast(perCycle: 3));

        Assert.Equal(3, (await relay.RunOnceAsync(Ct)).Claimed);
        Assert.Equal(2, (await relay.RunOnceAsync(Ct)).Claimed);
        Assert.Equal(1, sender.MaxInFlight);
    }

    [Fact]
    public async Task R21_an_older_row_is_superseded_only_by_a_row_newer_on_both_id_and_expiry_and_the_newest_is_always_sent()
    {
        var older = await QueueAsync(recipient: "same@example.test", expiresIn: TimeSpan.FromHours(23));
        var newer = await QueueAsync(recipient: "same@example.test", expiresIn: TimeSpan.FromHours(24));
        var laterButShorter = await QueueAsync(recipient: "other@example.test", expiresIn: TimeSpan.FromHours(24));
        var newerIdEarlierExpiry = await QueueAsync(recipient: "other@example.test", expiresIn: TimeSpan.FromHours(12));
        var sender = new RecordingSender();

        await Relay(sender).RunOnceAsync(Ct);

        Assert.Equal(("dead", "superseded"), ((await RowAsync(older.Id)).Status, (await RowAsync(older.Id)).Code));
        Assert.Equal(older.Id.ToString(), Assert.Single(_logs.Of(43010)).Fields["MessageId"]);
        Assert.Equal("sent", (await RowAsync(newer.Id)).Status);
        Assert.Equal("sent", (await RowAsync(laterButShorter.Id)).Status); // the other row is newer by id only
        Assert.Equal("sent", (await RowAsync(newerIdEarlierExpiry.Id)).Status);
        Assert.Equal([newer.Id, laterButShorter.Id, newerIdEarlierExpiry.Id], sender.Sent.Select(static m => m.CorrelationId));
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port; // closed again when disposed: connections are refused
    }
}
