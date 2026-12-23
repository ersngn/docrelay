using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Queueing;
using Microsoft.Extensions.DependencyInjection;

namespace DocRelay.IntegrationTests.Api;

/// <summary>T33, N01 design §4.4 on the composed API host: the host itself passes the directories of its two other rings, so the notification ring refuses each of them, creates no key there and
/// protects nothing. The Worker's side is in <see cref="WorkerHostTests"/>.</summary>
public sealed class InvitationProducerHostTests
{
    [Theory]
    [InlineData("Api:DataProtection:KeyDirectory")]
    [InlineData("Identity:OutboundProtection:KeyDirectory")]
    public async Task The_api_refuses_the_key_directory_of_another_ring_for_notifications(string other)
    {
        var directory = Directory.CreateTempSubdirectory("docrelay-api-shared-ring-").FullName;
        try
        {
            async Task<bool> ProtectsAsync(Dictionary<string, string?> settings)
            {
                settings["Automation:NotificationProtection:KeyDirectory"] = directory;
                settings["Automation:NotificationProtection:GenerateKeys"] = "true";
                await using var host = await TestApiHost.StartAsync(settings: settings);
                return host.Services.GetRequiredService<IInvitationPayloadProtector>().TryProtect(new NotificationBinding(Guid.CreateVersion7(), Guid.CreateVersion7(), "invitation"),
                    new InvitationContent(new string('s', 43), "Synthetic", DateTimeOffset.UtcNow, "Europe/Istanbul", "person@example.test", "en", DateTimeOffset.UtcNow.AddHours(72))) is not null;
            }

            Assert.False(await ProtectsAsync(new() { [other] = directory }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));

            Assert.True(await ProtectsAsync([])); // the control: alone it is accepted, and the first key appears
            Assert.Single(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
