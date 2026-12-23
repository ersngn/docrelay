using System.Buffers.Binary;
using System.Text.Json;
using DocRelay.Automation.Application.Invitations;

namespace DocRelay.Automation.Infrastructure.Protection;

/// <summary>
/// What the producer and the reader of payloads must agree on (N01 design §4.4). The sub-purposes are the workspace id, the notification id and the kind,
/// and nothing else: the framework writes purposes to its Trace log.
/// </summary>
internal static class InvitationPayloadFormat
{
    public const string ApplicationName = "DocRelay.Automation.Notifications";
    public const string Purpose = "DocRelay.Automation.Notification.v1";
    public const int Version = 1;

    private const uint PayloadMagic = 0x09F0C9F0; // the documented Data Protection payload header: this value, then the 16-byte key id

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };

    public static string[] Purposes(NotificationBinding binding) => [binding.WorkspaceId.ToString("N"), binding.NotificationId.ToString("N"), binding.Kind];

    /// <summary>The id of the key that encrypted a payload; null for bytes that are no Data Protection payload.</summary>
    public static Guid? KeyIdOf(byte[] payload) =>
        payload.Length >= 20 && BinaryPrimitives.ReadUInt32BigEndian(payload) == PayloadMagic ? new Guid(payload.AsSpan(4, 16)) : null;

    public static byte[] Serialize(InvitationPayload payload) => JsonSerializer.SerializeToUtf8Bytes(payload, Json);

    /// <summary>Throws <see cref="JsonException"/> for anything but a complete payload.</summary>
    public static InvitationPayload Deserialize(byte[] content) => JsonSerializer.Deserialize<InvitationPayload>(content, Json) ?? throw new JsonException("The payload is empty.");
}
