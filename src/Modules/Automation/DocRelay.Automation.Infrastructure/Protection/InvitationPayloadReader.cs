using System.Security.Cryptography;
using System.Text.Json;
using DocRelay.Automation.Application.Invitations.Delivery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>
/// The Worker's side of the notification ring (N01 design §4.4): it reads the ring and never creates a key. It is ready when the directory holds a
/// current key; that is checked again every minute, every few seconds while it is not ready, and at once when a payload cannot be read. A
/// ready ring can still be the wrong one: then its payloads are <see cref="PayloadReadingStatus.KeyUnavailable"/>. Whatever keeps the ring from opening, a
/// damaged key file included, is a reason: it is never ready without a ring, because the lane would then use up the attempts of every waiting message.
/// <para>After decryption the content must match its row. A payload that was moved to another row, or a row whose address, language or expiry was
/// changed, is invalid and is never sent.</para>
/// </summary>
internal sealed partial class InvitationPayloadReader(IOptions<NotificationProtectionOptions> options, OtherKeyDirectories others, TimeProvider clock,
    ILogger<InvitationPayloadReader> logger) : IInvitationPayloadReader, IDisposable
{
    private static readonly byte[] Probe = "readiness"u8.ToArray();
    private static readonly TimeSpan ReadyCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan NotReadyCheckInterval = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private KeyRing? _ring;
    private string? _problem;
    private long? _checkedAt;
    private bool _disposed;

    /// <summary>Why no payload can be read now (a setting, never a value), or null when the ring is ready.</summary>
    public string? NotReadyReason()
    {
        lock (_gate)
        {
            return Current(again: false) is null ? _problem ?? NotificationKeyDirectory.Unusable : null;
        }
    }

    public PayloadReading Read(StoredInvitation invitation)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        lock (_gate)
        {
            var reading = Read(Current(again: false), invitation);
            if (reading.Status != PayloadReadingStatus.Read)
            {
                // Only a ring opened just now decides: the key can be newer than the last look, and a ring whose own key has just ended fails for every payload.
                reading = Read(Current(again: true), invitation);
            }

            if (reading.Status == PayloadReadingStatus.Invalid)
            {
                LogInvalid(logger, invitation.Binding.NotificationId);
            }

            return reading;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _ring?.Owner.Dispose();
            _ring = null;
        }
    }

    private static PayloadReading Read(KeyRing? ring, StoredInvitation invitation)
    {
        if (ring is null)
        {
            return new PayloadReading(PayloadReadingStatus.KeyUnavailable);
        }

        try
        {
            var payload = InvitationPayloadFormat.Deserialize(ring.Protector.CreateProtector(InvitationPayloadFormat.Purposes(invitation.Binding))
                .Unprotect(invitation.ProtectedPayload));
            return payload.Version == InvitationPayloadFormat.Version && payload.RecipientEmail == invitation.RecipientEmail && payload.Locale == invitation.Locale
                   && payload.ExpiresAt == invitation.ExpiresAt
                ? new PayloadReading(PayloadReadingStatus.Read, payload.ToContent())
                : new PayloadReading(PayloadReadingStatus.Invalid);
        }
        catch (CryptographicException)
        {
            return new PayloadReading(InvitationPayloadFormat.KeyIdOf(invitation.ProtectedPayload) is { } id && !Holds(ring, id)
                ? PayloadReadingStatus.KeyUnavailable
                : PayloadReadingStatus.Invalid);
        }
        catch (JsonException)
        {
            return new PayloadReading(PayloadReadingStatus.Invalid);
        }
    }

    /// <summary>Whether the ring is known to hold the key. A ring that cannot be read now says nothing, and nothing is concluded about the payload.</summary>
    private static bool Holds(KeyRing ring, Guid id)
    {
        try
        {
            return ring.Keys.GetAllKeys().Any(k => k.KeyId == id);
        }
#pragma warning disable CA1031 // a damaged file in the directory, for example: the payload then waits like any payload without its key
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    private KeyRing? Current(bool again)
    {
        if (_disposed)
        {
            return null;
        }

        if (again || _checkedAt is not { } last || clock.GetElapsedTime(last) >= (_ring is null ? NotReadyCheckInterval : ReadyCheckInterval))
        {
            _checkedAt = clock.GetTimestamp();
            _ring?.Owner.Dispose(); // used under the lock only
            _ring = null;
            _problem = NotificationKeyDirectory.Problem(options.Value.KeyDirectory, others);
            _ring = _problem is null ? Open(options.Value.KeyDirectory!) : null; // Problem checked the directory
        }

        return _ring;
    }

    private KeyRing? Open(string directory)
    {
        ServiceProvider? owner = null;
        try
        {
            var services = new ServiceCollection();
            services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(directory)).SetApplicationName(InvitationPayloadFormat.ApplicationName)
                .DisableAutomaticKeyGeneration();
            owner = services.BuildServiceProvider();
            var keys = owner.GetRequiredService<IKeyManager>();
            var ring = owner.GetRequiredService<IDataProtectionProvider>().CreateProtector(InvitationPayloadFormat.Purpose);
            var probe = ring.Protect(Probe);
            // Whether the key has started is left to the framework, which allows for hosts whose clocks differ: a key that the API has just created is usable at once.
            if (ring.Unprotect(probe).AsSpan().SequenceEqual(Probe) && NotificationKeyDirectory.HoldsCurrentKeyOf(probe, directory, clock.GetUtcNow()))
            {
                var ready = new KeyRing(ring, keys, owner);
                owner = null; // owned by the ring from here
                return ready;
            }
        }
#pragma warning disable CA1031 // whatever the directory holds, a ring that cannot be opened is not usable: the lane stays closed
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            owner?.Dispose();
        }

        return null;
    }

    private sealed record KeyRing(IDataProtector Protector, IKeyManager Keys, ServiceProvider Owner);

    [LoggerMessage(EventId = 47002, Level = LogLevel.Warning,
        Message = "Notification {NotificationId}: its stored payload cannot be read or does not belong to its row; nothing is sent and the notification ends as failed")]
    private static partial void LogInvalid(ILogger logger, Guid notificationId);
}
