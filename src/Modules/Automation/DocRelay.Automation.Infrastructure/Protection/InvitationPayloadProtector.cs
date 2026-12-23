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
/// <para>It must not return what the Worker cannot read. The framework keeps its keys in memory for a day, so the ring is opened again every minute, and the key
/// of every payload must be in the directory and must not have ended. (A revoked key can still be used for that minute.) When the files of a ring that this process has used are gone, an unmounted volume for example,
/// no new key is created in their place: it would start a ring that the Worker does not share. A restart is the deliberate way to do that.</para>
/// </summary>
internal sealed partial class InvitationPayloadProtector(IOptions<NotificationProtectionOptions> options, OtherKeyDirectories others, TimeProvider clock,
    ILogger<InvitationPayloadProtector> logger) : IInvitationPayloadProtector
{
    private static readonly TimeSpan RingLifetime = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private IDataProtector? _ring;
    private long _openedAt;
    private bool _used;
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
            var payload = _ring is not null && clock.GetElapsedTime(_openedAt) < RingLifetime ? Protect(binding, plain, directory, reopen: false) : null;
            payload ??= Protect(binding, plain, directory, reopen: true); // the ring in memory can be out of date: only one opened just now decides
            if (payload is null)
            {
                return Unavailable(NotificationKeyDirectory.Unusable);
            }

            (_used, _reported) = (true, null);
            return payload;
        }
    }

    private byte[]? Protect(NotificationBinding binding, byte[] plain, string directory, bool reopen)
    {
        try
        {
            if (reopen)
            {
                _openedAt = clock.GetTimestamp();
                _ring = Open(directory);
            }

            var payload = _ring!.CreateProtector(InvitationPayloadFormat.Purposes(binding)).Protect(plain);
            return NotificationKeyDirectory.HoldsCurrentKeyOf(payload, directory, clock.GetUtcNow()) ? payload : null;
        }
#pragma warning disable CA1031 // whatever keeps the ring from working, the answer is the same: nothing can be queued now, and the caller fails its operation
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private IDataProtector Open(string directory)
    {
        var mayGenerate = options.Value.MayGenerateKeys && (!_used || Directory.EnumerateFiles(directory, "key-*.xml").Any());
        return DataProtectionProvider.Create(new DirectoryInfo(directory), builder =>
        {
            builder.SetApplicationName(InvitationPayloadFormat.ApplicationName);
            if (!mayGenerate)
            {
                builder.DisableAutomaticKeyGeneration();
            }
        }).CreateProtector(InvitationPayloadFormat.Purpose);
    }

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
