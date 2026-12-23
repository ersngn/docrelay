using System.Reflection;
using System.Runtime.CompilerServices;
using DocRelay.Automation.Contracts;
using DocRelay.Automation.Infrastructure.Delivery;
using DocRelay.Automation.Infrastructure.Persistence;
using DocRelay.BuildingBlocks.Infrastructure.Email;

namespace DocRelay.UnitTests.Automation;

/// <summary>
/// Safe text forms (owner clarification of the N01 approval; INV-5; the pattern of the Identity check I01-T03 L3): a record's generated <c>ToString</c> prints every property,
/// so an Automation record that holds text must redact it. Records whose text can never be personal or secret are listed here after review; a new record fails until it is.
/// </summary>
public sealed class AutomationRedactionTests
{
    /// <summary>Reviewed records: stable codes, statuses, identifiers and settings names only.</summary>
    private static readonly HashSet<string> NonSensitive = new(StringComparer.Ordinal)
    {
        "DocRelay.Automation.Application.Invitations.NotificationBinding",          // two ids and the kind
        "DocRelay.Automation.Domain.Notifications.ClosedAttempt",                   // a status and a stable code
        "DocRelay.Automation.Domain.Notifications.DeliveryRecording+Attempted",     // a number and a result
        "DocRelay.Automation.Domain.Notifications.DeliveryRecording+Finalized",     // a job code
        "DocRelay.Automation.Domain.Notifications.DeliveryResult",                  // a stable code
        "DocRelay.Automation.Domain.Notifications.DeliveryState",
        "DocRelay.Automation.Domain.Notifications.RecordingDecision",
        "DocRelay.Automation.Infrastructure.Delivery.DeliveryEnvironment",          // the environment's name
        "DocRelay.Automation.Infrastructure.Persistence.NotificationDeliveryStore+LockedNotification", // a status and a stable code
    };

    private static readonly Assembly[] Assemblies =
    [
        typeof(DocRelay.Automation.Contracts.AssemblyReference).Assembly,
        typeof(DocRelay.Automation.Domain.AssemblyReference).Assembly,
        typeof(DocRelay.Automation.Application.AssemblyReference).Assembly,
        typeof(DocRelay.Automation.Infrastructure.AssemblyReference).Assembly,
        typeof(DocRelay.Automation.Endpoints.AssemblyReference).Assembly,
    ];

    [Fact]
    public void Every_automation_record_that_holds_text_redacts_its_string_form()
    {
        var printing = Assemblies.SelectMany(static a => a.GetTypes())
            .Where(static t => t.GetMethod("<Clone>$") is not null
                || (t.IsValueType && t.GetMethod("PrintMembers", BindingFlags.NonPublic | BindingFlags.Instance) is not null))
            .Where(static t => t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(static p => p.Name != "EqualityContract" && (p.PropertyType == typeof(string) || p.PropertyType == typeof(byte[])
                    || (p.PropertyType.Assembly.GetName().Name!.StartsWith("DocRelay.", StringComparison.Ordinal) && !p.PropertyType.IsEnum))))
            .Where(static t => t.GetMethod(nameof(ToString), BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)!
                .GetCustomAttribute<CompilerGeneratedAttribute>() is not null)
            .Select(static t => t.FullName!)
            .ToHashSet(StringComparer.Ordinal);

        var unreviewed = printing.Except(NonSensitive).Order(StringComparer.Ordinal).ToList();
        var stale = NonSensitive.Except(printing).Order(StringComparer.Ordinal).ToList();
        Assert.True(unreviewed.Count == 0, "records printing their text: " + string.Join(", ", unreviewed));
        Assert.True(stale.Count == 0, "reviewed records that no longer print text: " + string.Join(", ", stale));
    }

    /// <summary>The types the owner named, with their real content.</summary>
    [Fact]
    public void The_request_its_secret_the_provider_input_and_the_rows_print_nothing()
    {
        const string token = "Ab-_0123456789abcdefghijklmnopqrstuvwxyzABCDEF";
        var request = new InvitationRequest(Guid.CreateVersion7(), 1, new InvitationSecret(token), DateTimeOffset.UtcNow, "person@example.test", "en", "Acme Studio", DateTimeOffset.UtcNow, "Etc/UTC");
        var input = new InvitationEmailInput(new EmailMessage("person@example.test", "Acme Studio has requested", $"https://portal.example.test/en/r/{token}", "<p>Acme Studio</p>", Guid.CreateVersion7()));
        var row = new NotificationRow { DeliveryAddress = "person@example.test", ProtectedPayload = [1, 2, 3] };

        foreach (var text in new[] { request.ToString(), $"{request}", request.Secret.ToString(), input.ToString(), input.Message.ToString(), row.ToString() })
        {
            Assert.Contains("redacted", text, StringComparison.Ordinal);
            foreach (var secret in new[] { token, "person", "Acme", "portal" })
            {
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
