using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocRelay.Tests.Shared;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace DocRelay.IntegrationTests.Email;

/// <summary>One message as Mailpit's API lists it (the fields the tests read).</summary>
public sealed record MailpitMessage(
    [property: JsonPropertyName("ID")] string Id,
    [property: JsonPropertyName("MessageID")] string MessageId,
    [property: JsonPropertyName("Subject")] string Subject,
    [property: JsonPropertyName("From")] MailpitAddress From,
    [property: JsonPropertyName("To")] IReadOnlyList<MailpitAddress> To);

public sealed record MailpitAddress([property: JsonPropertyName("Name")] string Name, [property: JsonPropertyName("Address")] string Address);

/// <summary>A message's bodies as Mailpit renders them.</summary>
public sealed record MailpitBody([property: JsonPropertyName("Text")] string Text, [property: JsonPropertyName("HTML")] string Html);

/// <summary>
/// Mailpit v1.34.1 at the owner-approved digest (ADR-015 A7, D2), started by the test run on free loopback ports with
/// chaos enabled (tests only). It relays nothing: Mailpit has no forwarding configured, so a "sent" message ends here.
/// </summary>
public sealed class MailpitFixture : IAsyncLifetime
{
    public const string Image = "axllent/mailpit@sha256:1c0beb8db617aa61841cfcbb166529a6c246f606059038e3b0bf08d609fbfb3d";
    private const int SmtpPort = 1025;
    private const int ApiPort = 8025;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private IContainer _container = null!;
    private HttpClient _api = null!;

    /// <summary>The SMTP endpoint (an IP literal, as the adapter's plaintext rule requires).</summary>
    public string Host => "127.0.0.1";

    public int Port { get; private set; }

    public Uri ApiBase { get; private set; } = null!;

    private static IContainer Build() => new ContainerBuilder(Image)
        .WithCommand("--enable-chaos")
        .WithPortBinding(SmtpPort, assignRandomHostPort: true)
        .WithPortBinding(ApiPort, assignRandomHostPort: true)
        .WithCreateParameterModifier(static parameters =>
        {
            // Loopback only: nothing outside this machine can reach the test mail server.
            foreach (var binding in (parameters.HostConfig?.PortBindings ?? throw new InvalidOperationException("No port bindings.")).Values.SelectMany(static b => b))
            {
                binding.HostIP = "127.0.0.1";
            }
        })
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(static r => r.ForPort(ApiPort).ForPath("/readyz")))
        .Build();

    public async ValueTask InitializeAsync()
    {
        _container = await TransientPortPublicationRetry.StartAsync("Mailpit", Build, c => c.StartAsync());
        Port = _container.GetMappedPublicPort(SmtpPort);
        ApiBase = new Uri($"http://127.0.0.1:{_container.GetMappedPublicPort(ApiPort)}/");
        _api = new HttpClient { BaseAddress = ApiBase, Timeout = TimeSpan.FromSeconds(10) };
    }

    public async ValueTask DisposeAsync()
    {
        _api.Dispose();
        await _container.DisposeAsync();
    }

    public async Task ClearAsync()
    {
        using var response = await _api.DeleteAsync(new Uri("api/v1/messages", UriKind.Relative), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        await SetChaosAsync(null);
    }

    public async Task<IReadOnlyList<MailpitMessage>> MessagesAsync()
    {
        var page = await _api.GetFromJsonAsync<JsonElement>("api/v1/messages", TestContext.Current.CancellationToken);
        return page.GetProperty("messages").Deserialize<List<MailpitMessage>>(Json)!;
    }

    /// <summary>Waits (bounded) until at least <paramref name="count"/> messages arrived.</summary>
    public async Task<IReadOnlyList<MailpitMessage>> WaitForMessagesAsync(int count, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var messages = await MessagesAsync();
            if (messages.Count >= count || DateTime.UtcNow > deadline)
            {
                return messages;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    public Task<MailpitBody?> BodyAsync(string id) =>
        _api.GetFromJsonAsync<MailpitBody>($"api/v1/message/{Uri.EscapeDataString(id)}", Json, TestContext.Current.CancellationToken);

    public Task<string> RawAsync(string id) =>
        _api.GetStringAsync(new Uri($"api/v1/message/{Uri.EscapeDataString(id)}/raw", UriKind.Relative), TestContext.Current.CancellationToken);

    /// <summary>Mailpit chaos (tests only): a stage (Sender, Recipient, Authentication) answers this code every time.</summary>
    public async Task SetChaosAsync(string? stage, int code = 451)
    {
        var triggers = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Sender"] = new { ErrorCode = 451, Probability = 0 },
            ["Recipient"] = new { ErrorCode = 451, Probability = 0 },
            ["Authentication"] = new { ErrorCode = 451, Probability = 0 },
        };
        if (stage is not null)
        {
            triggers[stage] = new { ErrorCode = code, Probability = 100 };
        }

        using var response = await _api.PutAsJsonAsync("api/v1/chaos", triggers, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
