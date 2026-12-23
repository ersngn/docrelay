using DocRelay.BuildingBlocks.Infrastructure.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Persistence;
using DocRelay.IntegrationTests.Database;
using DocRelay.IntegrationTests.Email;
using DocRelay.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static DocRelay.IntegrationTests.Database.TenantTestHelpers;

namespace DocRelay.IntegrationTests.Automation;

/// <summary>
/// T31 (N01 criteria 1 and 2): the real Worker host, started as its Program starts it and configured by settings only, delivers queued invitations to Mailpit, the local mail server. Each recipient
/// gets the email in their own language with the right link, date and zone. Nothing leaves the machine.
/// </summary>
[Collection(RegistryDdlCollection.Name)]
public sealed class InvitationEndToEndTests(PostgresFixture fixture, MailpitFixture mailpit) : IClassFixture<MailpitFixture>, IAsyncLifetime
{
    private IsolatedDatabase db = null!;
    private InvitationKit _k = null!; // queues, as the API will; its own Worker graph runs nothing here
    private readonly EventCapture _logs = new();

    public async ValueTask InitializeAsync()
    {
        db = await IsolatedDatabase.CreateAsync(fixture, nameof(InvitationEndToEndTests));
        _k = await InvitationKit.CreateAsync(db);
        await mailpit.ClearAsync();
    }

    public ValueTask DisposeAsync() => TestCleanup.DisposeAllAsync(_k, db);

    private IHost Worker(params (string Key, string? Value)[] overrides)
    {
        var settings = InvitationKit.WorkerSettings(_k.Keys, mailpit.Port);
        settings[$"ConnectionStrings:{PersistenceServiceCollectionExtensions.RuntimeConnectionStringName}"] = db.RuntimeConnectionString;
        settings[$"ConnectionStrings:{JobRuntimeServiceCollectionExtensions.SchedulerConnectionStringName}"] = db.SchedulerConnectionString;
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        var builder = WorkerHost.CreateBuilder(["--environment", Environments.Development,
            .. settings.Where(static s => s.Value is not null).SelectMany(static s => new[] { $"--{s.Key}", s.Value! })]);
        builder.Logging.ClearProviders().AddProvider(_logs).SetMinimumLevel(LogLevel.Trace);
        builder.Services.Configure<HostOptions>(static o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
        return builder.Build();
    }

    private Task UntilFinalAsync(Guid id) =>
        _k.UntilAsync("SELECT count(*) FROM automation.notifications WHERE id = $1 AND status NOT IN ('queued', 'sending')", "the invitation's end", id);

    [Fact]
    public async Task T31_the_worker_delivers_each_invitation_in_the_recipients_language()
    {
        using var host = Worker();
        await host.StartAsync(Ct);
        try
        {
            var turkish = await _k.QueueAsync(InvitationKit.Request("tr") with { RecipientEmail = "sentinel.alici@example.test", BusinessName = "Örnek Muhasebe A.Ş." });
            var english = await _k.QueueAsync(InvitationKit.Request() with { RecipientEmail = "sentinel.reader@example.test", TimeZoneId = "America/New_York" });
            await UntilFinalAsync(turkish.Id);
            await UntilFinalAsync(english.Id);

            var messages = await mailpit.WaitForMessagesAsync(2);
            Assert.Equal(2, messages.Count);
            var (tr, en) = (messages.Single(static m => m.To[0].Address == "sentinel.alici@example.test"), messages.Single(static m => m.To[0].Address == "sentinel.reader@example.test"));
            Assert.Equal(("Örnek Muhasebe A. Ş. sizden belge talep ediyor", $"{turkish.SendJob:D}@docrelay.example.test"), (tr.Subject, tr.MessageId));
            Assert.Equal(("Sentinel Studio has requested documents from you", $"{english.SendJob:D}@docrelay.example.test"), (en.Subject, en.MessageId));
            Assert.Equal(("DocRelay", "no-reply@docrelay.example.test"), (en.From.Name, en.From.Address));

            var (trBody, enBody) = ((await mailpit.BodyAsync(tr.Id))!, (await mailpit.BodyAsync(en.Id))!);
            Assert.Contains("Son tarih: 15 Ocak 2027 17:00 (Europe/Istanbul)", trBody.Text, StringComparison.Ordinal);
            Assert.Contains("Due date: 15 January 2027 09:00 (America/New_York)", enBody.Text, StringComparison.Ordinal);
            foreach (var (body, locale) in new[] { (trBody, "tr"), (enBody, "en") })
            {
                var link = $"{InvitationKit.Origin}/{locale}/r/{InvitationKit.Token}";
                Assert.Contains(link, body.Text, StringComparison.Ordinal);
                Assert.Contains($"href=\"{link}\"", body.Html, StringComparison.Ordinal);
                Assert.DoesNotContain($"/{(locale == "tr" ? "en" : "tr")}/r/", body.Text + body.Html, StringComparison.Ordinal);
            }

            Assert.Equal("sent/- erased sent [1:sent]", await _k.NotificationAsync(turkish.Id));
            Assert.Equal("sent/- erased sent [1:sent]", await _k.NotificationAsync(english.Id));
            var raw = await mailpit.RawAsync(en.Id);
            Assert.Contains("multipart/alternative", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("attachment", raw, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await host.StopAsync(Ct);
        }

        AssertNoSentinelInTheHostsLogs();
    }

    /// <summary>§4.6 on the host: the switch is off unless it is set. The waiting invitation is not touched, the log names the setting once, and the expiry still runs.</summary>
    [Fact]
    public async Task Without_the_switch_the_worker_sends_nothing_and_still_expires()
    {
        using var host = Worker(("Automation:EmailDelivery:Enabled", null));
        var waiting = await _k.QueueAsync();
        var expiring = await _k.QueueAsync();
        await _k.ElapseAsync(expiring.ExpiryJob, TimeSpan.FromHours(73));
        await host.StartAsync(Ct);
        try
        {
            await UntilFinalAsync(expiring.Id);
            Assert.Equal("failed/expired erased", await _k.NotificationAsync(expiring.Id));
            Assert.Equal("queued/- payload", await _k.NotificationAsync(waiting.Id));
            Assert.Equal("queued/- pointer queued after 0", await _k.JobAsync(waiting.SendJob));
            Assert.Equal("Automation:EmailDelivery:Enabled (off)", Assert.Single(_logs.Of(46101)).Fields["Reason"]);
            Assert.Empty(await mailpit.MessagesAsync());
        }
        finally
        {
            await host.StopAsync(Ct);
        }

        AssertNoSentinelInTheHostsLogs();
    }

    private void AssertNoSentinelInTheHostsLogs()
    {
        Assert.NotEmpty(_logs.Events);
        Assert.DoesNotContain(_logs.Events, static e => $"{e.Message} {e.Exception} {string.Join(' ', e.Fields.Values)}".Contains("sentinel", StringComparison.OrdinalIgnoreCase));
    }
}
