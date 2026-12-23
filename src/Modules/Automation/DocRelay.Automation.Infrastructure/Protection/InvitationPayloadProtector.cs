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
/// <para>The framework keeps its keys in memory for a day. The directory is therefore looked at for every payload: one whose key is no longer there could be
/// read by nobody else, and the framework would later create a lost directory again, with a ring that the Worker does not share.</para>
/// </summary>
internal sealed partial class InvitationPayloadProtector(IOptions<NotificationProtectionOptions> options, OtherKeyDirectories others, ILogger<InvitationPayloadProtector> logger)
    : IInvitationPayloadProtector
{
    private readonly Lock _gate = new();
    private IDataProtector? _ring;
    private string? _reported;

    public byte[]? TryProtect(NotificationBinding binding, InvitationContent content)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(content);
        var plain = InvitationPayloadFormat.Serialize(InvitationPayload.Of(content));
        lock (_gate)
        {
            if (NotificationKeyDirectory.Problem(options.Value.KeyDirectory, others) is { } problem)
            {
                return Unavailable(problem);
            }

            var directory = options.Value.KeyDirectory!; // Problem checked it
            try
            {
                var payload = (_ring ??= Open(directory)).CreateProtector(InvitationPayloadFormat.Purposes(binding)).Protect(plain);
                if (NotificationKeyDirectory.HoldsKeyOf(payload, directory))
                {
                    _reported = null;
                    return payload;
                }
            }
#pragma warning disable CA1031 // whatever keeps the ring from working, the answer is the same: nothing can be queued now, and the caller fails its operation
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            return Unavailable(NotificationKeyDirectory.Unusable);
        }
    }

    /// <summary>Encrypting fails without a current key: the framework refuses an empty, expired or revoked ring when it may not create a key.</summary>
    private IDataProtector Open(string directory) =>
        DataProtectionProvider.Create(new DirectoryInfo(directory), builder =>
        {
            builder.SetApplicationName(InvitationPayloadFormat.ApplicationName);
            if (!options.Value.MayGenerateKeys)
            {
                builder.DisableAutomaticKeyGeneration();
            }
        }).CreateProtector(InvitationPayloadFormat.Purpose);

    private byte[]? Unavailable(string reason)
    {
        _ring = null; // the next call opens it again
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
