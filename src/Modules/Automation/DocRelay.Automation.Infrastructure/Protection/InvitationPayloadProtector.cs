using System.Security.Cryptography;
using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Queueing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>
/// The API's side of the notification ring: it encrypts, and on the one designated instance the framework may create the key (N01 design §4.4). It uses a
/// provider of its own, without the host's logger, and never the host's <see cref="IDataProtectionProvider"/>. A ring that is not usable is tried again at
/// the next call, so an instance becomes ready without a restart. It is part of the port's closure (ADR-019 §2.5.2) and therefore locates no service.
/// </summary>
internal sealed partial class InvitationPayloadProtector(IOptions<NotificationProtectionOptions> options, OtherKeyDirectories others, ILogger<InvitationPayloadProtector> logger)
    : IInvitationPayloadProtector
{
    private static readonly byte[] Probe = "readiness"u8.ToArray();

    private readonly Lock _gate = new();
    private IDataProtector? _ring;
    private string? _reported;

    public byte[]? TryProtect(NotificationBinding binding, InvitationContent content)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(content);
        lock (_gate)
        {
            if ((_ring ??= Open()) is not { } ring)
            {
                return null;
            }

            try
            {
                return ring.CreateProtector(InvitationPayloadFormat.Purposes(binding)).Protect(InvitationPayloadFormat.Serialize(InvitationPayload.Of(content)));
            }
            catch (CryptographicException) // the ring's last key ended and this instance may not create one
            {
                _ring = null;
                return Unavailable<byte[]>(NotificationKeyDirectory.Unusable);
            }
        }
    }

    private IDataProtector? Open()
    {
        if (NotificationKeyDirectory.Problem(options.Value.KeyDirectory, others) is { } problem)
        {
            return Unavailable<IDataProtector>(problem);
        }

        try
        {
            var provider = DataProtectionProvider.Create(new DirectoryInfo(options.Value.KeyDirectory!), builder => // Problem checked the directory
            {
                builder.SetApplicationName(InvitationPayloadFormat.ApplicationName);
                if (!options.Value.MayGenerateKeys)
                {
                    builder.DisableAutomaticKeyGeneration();
                }
            });
            var ring = provider.CreateProtector(InvitationPayloadFormat.Purpose);
            if (ring.Unprotect(ring.Protect(Probe)).AsSpan().SequenceEqual(Probe)) // fails without a current key: expired and revoked ones do not count
            {
                _reported = null;
                return ring;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
        }

        return Unavailable<IDataProtector>(NotificationKeyDirectory.Unusable);
    }

    private T? Unavailable<T>(string reason)
        where T : class
    {
        if (reason != _reported)
        {
            _reported = reason; // once per reason: every refused call would repeat it
            LogUnavailable(logger, reason);
        }

        return null;
    }

    [LoggerMessage(EventId = 47001, Level = LogLevel.Error, Message = "Invitation emails cannot be queued: {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string reason);
}
