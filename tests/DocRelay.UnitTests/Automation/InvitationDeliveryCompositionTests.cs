using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Queueing;
using DocRelay.Automation.Contracts;
using DocRelay.Automation.Infrastructure;
using DocRelay.Automation.Infrastructure.Delivery;
using DocRelay.Automation.Infrastructure.Protection;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.UnitTests.Automation;

/// <summary>
/// The Worker's gate, links and result mapping, and what each host registers (N01 design §4.2, §4.5–§4.7; matrix T9, T11, T15, T33, T40). The gate is the real one, composed by
/// the Worker's own registration from configuration.
/// </summary>
public sealed class InvitationDeliveryCompositionTests : IDisposable
{
    private readonly NotificationRing _ring = new();
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        _owned.ForEach(static d => d.Dispose());
        _ring.Dispose();
    }

    private Dictionary<string, string?> Settings()
    {
        var keys = _ring.Directory_("keys");
        if (Directory.GetFiles(keys).Length == 0)
        {
            NotificationRing.AddKey(keys, TimeSpan.FromDays(-1), TimeSpan.FromDays(30));
        }

        return new Dictionary<string, string?>
        {
            ["Automation:EmailDelivery:Enabled"] = "true",
            ["Automation:EmailDelivery:RecipientOrigin"] = "https://portal.example.test",
            ["Automation:NotificationProtection:KeyDirectory"] = keys,
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = "2525",
            ["Email:Smtp:Security"] = "None",
            ["Email:Smtp:AllowUnencryptedLoopback"] = "true",
            ["Email:Smtp:FromAddress"] = "no-reply@docrelay.example.test",
            ["Email:Smtp:MessageIdDomain"] = "docrelay.example.test",
        };
    }

    private (ServiceProvider Services, IConfigurationRoot Configuration) Worker(Dictionary<string, string?> settings, params string?[] otherKeyDirectories)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        new AutomationModule().AddServices(services, configuration);
        services.AddDocRelayMessaging(configuration, durableIdempotency: false);
        services.AddInvitationDelivery(configuration, "Testing", otherKeyDirectories);
        var provider = services.BuildServiceProvider();
        _owned.Add(provider);
        return (provider, configuration);
    }

    private string? ClosedReason(Dictionary<string, string?> settings, params string?[] otherKeyDirectories) =>
        Worker(settings, otherKeyDirectories).Services.GetRequiredService<InvitationEmailGate>().ClosedReason();

    /// <summary>T15 per condition: with everything in order the lane is open; each missing piece alone closes it and is named, never shown.</summary>
    [Fact]
    public void Each_condition_alone_closes_the_lane_and_names_its_setting()
    {
        Assert.Null(ClosedReason(Settings()));

        string? Without(string key, string? value)
        {
            var settings = Settings();
            settings[key] = value;
            return ClosedReason(settings);
        }

        Assert.Equal("Automation:EmailDelivery:Enabled (off)", Without("Automation:EmailDelivery:Enabled", null)); // off by default
        Assert.Equal("Automation:EmailDelivery:Enabled (off)", Without("Automation:EmailDelivery:Enabled", "false"));
        Assert.Equal("Automation:EmailDelivery:Enabled (off)", Without("Automation:EmailDelivery:Enabled", "ture")); // a typing error is off, not an exception
        Assert.Equal("Email:Smtp (not_configured)", Without("Email:Smtp:Host", null));
        Assert.Equal("Email:Smtp (invalid_configuration: Security)", Without("Email:Smtp:AllowUnencryptedLoopback", "false"));
        Assert.Equal("Automation:EmailDelivery:RecipientOrigin (missing or not an origin)", Without("Automation:EmailDelivery:RecipientOrigin", null));
        Assert.Equal("Automation:EmailDelivery:RecipientOrigin (missing or not an origin)", Without("Automation:EmailDelivery:RecipientOrigin", "https://portal.example.test/x"));
        Assert.Equal(NotificationKeyDirectory.Missing, Without("Automation:NotificationProtection:KeyDirectory", null));
        Assert.Equal(NotificationKeyDirectory.Unusable, Without("Automation:NotificationProtection:KeyDirectory", _ring.Directory_("empty")));
        Assert.Equal(NotificationKeyDirectory.Shared, ClosedReason(Settings(), _ring.Directory_("keys")));
    }

    /// <summary>T40: the switch is read at each check, so a change of a reloadable source acts without a restart, in both directions.</summary>
    [Fact]
    public void The_switch_acts_at_the_next_check()
    {
        var (services, configuration) = Worker(Settings());
        var gate = services.GetRequiredService<InvitationEmailGate>();
        Assert.Null(gate.ClosedReason());

        configuration["Automation:EmailDelivery:Enabled"] = "false";
        configuration.Reload();
        Assert.Equal("Automation:EmailDelivery:Enabled (off)", gate.ClosedReason());

        configuration["Automation:EmailDelivery:Enabled"] = "true";
        configuration.Reload();
        Assert.Null(gate.ClosedReason());
    }

    [Theory]
    [InlineData("https://portal.example.test", "Production", "https://portal.example.test/tr/r/T0-_k")]
    [InlineData("https://portal.example.test:8443", "Production", "https://portal.example.test:8443/tr/r/T0-_k")]
    [InlineData("http://127.0.0.1:3000", "Development", "http://127.0.0.1:3000/tr/r/T0-_k")]
    [InlineData("http://[::1]:3000", "testing", "http://[::1]:3000/tr/r/T0-_k")]
    [InlineData("http://127.0.0.1:3000", "Production", null)] // http only in a local environment
    [InlineData("http://127.0.0.1:3000", "", null)]
    [InlineData("http://portal.example.test", "Development", null)]
    [InlineData("http://localhost:3000", "Development", null)] // a name, not an address
    [InlineData("https://portal.example.test/", "Production", "https://portal.example.test/tr/r/T0-_k")]
    [InlineData("https://portal.example.test/path", "Production", null)]
    [InlineData("https://portal.example.test?q=1", "Production", null)]
    [InlineData("https://portal.example.test/#f", "Production", null)]
    [InlineData("https://user:x@portal.example.test", "Production", null)]
    [InlineData("ftp://portal.example.test", "Production", null)]
    [InlineData("portal.example.test", "Production", null)]
    [InlineData("", "Production", null)]
    [InlineData(null, "Production", null)]
    public void A_link_is_the_configured_origin_the_language_and_the_token(string? origin, string environment, string? expected)
    {
        var services = new ServiceCollection();
        services.AddOptions<InvitationDeliveryOptions>().Configure(o => o.RecipientOrigin = origin);
        services.AddSingleton(new DeliveryEnvironment(environment)).AddSingleton<RecipientLinks>();
        using var provider = services.BuildServiceProvider();
        var links = provider.GetRequiredService<RecipientLinks>();

        Assert.Equal(expected is not null, links.HasOrigin);
        if (expected is null)
        {
            Assert.Throws<InvalidOperationException>(() => links.For("tr", "T0-_k"));
        }
        else
        {
            Assert.Equal(expected, links.For("tr", "T0-_k"));
        }
    }

    /// <summary>T9 (second half) and T11: every outcome the sender can report, and what the job records for it. A failure without the mark is unknown.</summary>
    [Theory]
    [InlineData("accepted", "Accepted/accepted/- answered")]
    [InlineData("recipient_rejected", "Refused/recipient_rejected/provider_refused answered")]
    [InlineData("message_rejected", "Refused/message_rejected/provider_refused answered")]
    [InlineData("recipient_invalid", "Refused/recipient_invalid/payload_invalid")]   // never left this process
    [InlineData("message_too_large", "Refused/message_too_large/payload_invalid")]
    [InlineData("message_invalid", "Refused/message_invalid/payload_invalid")]
    [InlineData("smtp_4xx", "NotAccepted/smtp_4xx/- answered")]
    [InlineData("sender_rejected", "NotAccepted/sender_rejected/- answered unavailable")]
    [InlineData("service_unavailable", "NotAccepted/service_unavailable/- answered unavailable")]
    [InlineData("connection_failed", "NotAccepted/connection_failed/- unavailable")]
    [InlineData("tls_failed", "NotAccepted/tls_failed/- unavailable")]
    [InlineData("auth_failed", "NotAccepted/auth_failed/- unavailable")]
    [InlineData("sender_disabled", "NotAccepted/sender_disabled/- unavailable")]
    [InlineData("submission_interrupted", "NotAccepted/submission_interrupted/-")]
    [InlineData("a login the server demands", "NotAccepted/auth_failed/- unavailable")] // the answer counts, not the interruption that Identity's relay knows
    [InlineData("a refused DATA", "Refused/message_rejected/provider_refused answered")]
    [InlineData("submission_interrupted after the recipient", "Unknown/outcome_unknown/outcome_unknown")]
    [InlineData("a sender without the mark", "Unknown/outcome_unknown/outcome_unknown")]
    [InlineData("a sender without the mark, unavailable", "Unknown/outcome_unknown/outcome_unknown")]
    public async Task Every_outcome_of_the_sender_has_one_meaning(string outcome, string expected)
    {
        var reported = outcome switch
        {
            "accepted" => SendOutcome.Accepted,
            "recipient_rejected" or "message_rejected" or "recipient_invalid" or "message_too_large" or "message_invalid" => SendOutcome.Permanent(outcome),
            "smtp_4xx" or "submission_interrupted" => SendOutcome.Transient(outcome, definitelyNotAccepted: true),
            "submission_interrupted after the recipient" => SendOutcome.Transient("submission_interrupted"),
            "a login the server demands" => SendOutcome.Interrupted(SendOutcome.Transient("auth_failed", serverUnavailable: true, definitelyNotAccepted: true)),
            "a refused DATA" => SendOutcome.Interrupted(SendOutcome.Permanent("message_rejected")),
            "a sender without the mark" => SendOutcome.Transient("other_failure"),
            "a sender without the mark, unavailable" => SendOutcome.Transient("connection_failed", serverUnavailable: true),
            _ => SendOutcome.Transient(outcome, serverUnavailable: true, definitelyNotAccepted: true),
        };
        var sender = new OneOutcome(reported);
        var input = new InvitationEmailInput(new EmailMessage("a@example.test", "s", "t", "h", Guid.CreateVersion7()));

        var result = await new InvitationEmailExecutor(sender).ExecuteAsync(input, TestContext.Current.CancellationToken);

        Assert.Equal(expected, $"{result.Kind}/{result.Code}/{result.JobErrorCode ?? "-"}{(result.ProviderAnswered ? " answered" : "")}{(result.ProviderUnavailable ? " unavailable" : "")}");
        Assert.Same(input.Message, Assert.Single(sender.Sent)); // one call, with the composed email
        Assert.Equal(TimeSpan.Zero, result.MinimumRetryDelay);
    }

    /// <summary>§4.2, T33: the module alone, and the Worker, answer Unavailable; the class that encrypts exists in the API's composition only.</summary>
    [Fact]
    public async Task Only_the_api_registration_can_queue_and_encrypt()
    {
        var (worker, _) = Worker(Settings());
        var port = worker.CreateScope().ServiceProvider.GetRequiredService<IInvitationNotifications>();
        Assert.IsType<UnavailableInvitationNotifications>(port);
        Assert.Null(worker.GetService<IInvitationPayloadProtector>());
        var secret = new InvitationSecret(new string('a', 43));
        var answer = await port.QueueAsync(new InvitationRequest(Guid.CreateVersion7(), 1, secret, DateTimeOffset.UtcNow.AddDays(1), "a@example.test", "tr", "Acme", DateTimeOffset.UtcNow, "Etc/UTC"),
            TestContext.Current.CancellationToken);
        Assert.Equal(new InvitationQueueResult(InvitationQueueStatus.Unavailable, null), answer);

        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddLogging();
        new AutomationModule().AddServices(services, configuration);
        services.AddDocRelayMessaging(configuration, durableIdempotency: false);
        services.AddInvitationNotifications(configuration);
        var registered = Assert.Single(services, static d => d.ServiceType == typeof(IInvitationNotifications));
        Assert.Equal((typeof(InvitationNotifications), ServiceLifetime.Scoped), (registered.ImplementationType, registered.Lifetime)); // by type, no factory (INV-10)
        Assert.DoesNotContain(services, static d => d.ServiceType == typeof(InvitationPayloadReader) || d.ServiceType == typeof(IJobExecutor));
    }

    /// <summary>OD-N01-8: the approved values of the send job, and the expiry in the default lane without a provider.</summary>
    [Fact]
    public void The_job_types_carry_the_approved_values_and_are_complete_in_the_worker()
    {
        var send = NotificationJobs.SendInvitation;
        Assert.Equal((JobLane.Email, ExternalOutcomePolicy.DeadLetterOnAmbiguous, 8), (send.Lane, send.ExternalOutcomePolicy, send.MaxAttempts));
        Assert.Equal((TimeSpan.FromMinutes(1), TimeSpan.FromHours(2), TimeSpan.FromSeconds(25)), (send.RetryBase, send.RetryCap, send.ExecutionBudget));
        var expire = NotificationJobs.ExpireNotification;
        Assert.Equal((JobLane.Default, ExternalOutcomePolicy.None, 20), (expire.Lane, expire.ExternalOutcomePolicy, expire.MaxAttempts)); // hours, not minutes: only it erases a secret that is never sent
        Assert.Equal((TimeSpan.FromMinutes(1), TimeSpan.FromHours(2)), (expire.RetryBase, expire.RetryCap));

        Worker(new Dictionary<string, string?>()).Services.GetRequiredService<JobTypeRegistry>().EnsureWorkerReady(); // also without any setting
    }

    private sealed class OneOutcome(SendOutcome outcome) : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public bool IsConfigured => true;

        public Task<SendOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.FromResult(outcome);
        }
    }
}
