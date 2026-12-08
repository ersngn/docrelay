using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using DocRelay.Identity.Domain.Accounts;

namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

/// <summary>How reading a claimed row's payload ended.</summary>
public enum PayloadReadStatus
{
    /// <summary>The binding verified and the token has the expected shape.</summary>
    Read,

    /// <summary>The payload's key is not in the relay's key ring (a ring problem until proven otherwise).</summary>
    KeyUnavailable,

    /// <summary>The row cannot be delivered as it is (integrity, format, version or locale); dead letter.</summary>
    Undeliverable,
}

/// <summary>The result of <see cref="OutboundPayloadReader.Read"/>; <see cref="Token"/> only when <see cref="PayloadReadStatus.Read"/>.</summary>
public sealed record PayloadRead(PayloadReadStatus Status, string Code, string? Token)
{
    public override string ToString() => $"{nameof(PayloadRead)} {{ {Status}, {Code} }}";
}

/// <summary>
/// Verifies a claimed row's payload against its binding (ADR-015 A2.5/A3.5, Amendment A7) with the relay's read-only key
/// ring. An <c>Unprotect</c> failure is split by the documented Data Protection payload header (magic <c>0x09F0C9F0</c>,
/// then the 16-byte key id): a key the ring does not hold is <see cref="PayloadReadStatus.KeyUnavailable"/> (the relay then
/// forces a ring check); a present key that fails authentication (tampering, a changed binding), a wrong header or
/// invalid content is undeliverable (<c>payload_invalid</c>). Unsupported payload versions and locales are undeliverable
/// before any decryption.
/// </summary>
public sealed class OutboundPayloadReader(OutboundMessageProtector protector) : IDisposable
{
    private const uint MagicHeader = 0x09F0C9F0;
    private const int TokenLength = 64;

    public bool IsReady => protector.IsReady;

    /// <summary>Releases the relay-mode protector (idempotent; the container may dispose it too).</summary>
    public void Dispose() => protector.Dispose();

    public bool CheckReadyNow() => protector.CheckReadyNow();

    public PayloadRead Read(ClaimedOutboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.KeyVersion != OutboundMessageProtector.PayloadVersion)
        {
            return new PayloadRead(PayloadReadStatus.Undeliverable, "payload_version_unsupported", null);
        }

        if (!AccountRules.IsSupportedLocale(message.Locale))
        {
            return new PayloadRead(PayloadReadStatus.Undeliverable, "locale_unsupported", null);
        }

        OutboundPayload payload;
        try
        {
            payload = protector.Unprotect(message.Binding, message.Payload);
        }
        catch (InvalidOperationException)
        {
            return new PayloadRead(PayloadReadStatus.KeyUnavailable, "key_unavailable", null); // the ring stopped being ready
        }
        catch (CryptographicException)
        {
            return KeyId(message.Payload) is { } keyId && !protector.HasKey(keyId)
                ? new PayloadRead(PayloadReadStatus.KeyUnavailable, "key_unavailable", null)
                : new PayloadRead(PayloadReadStatus.Undeliverable, "payload_invalid", null);
        }
        catch (JsonException)
        {
            return new PayloadRead(PayloadReadStatus.Undeliverable, "payload_invalid", null);
        }

        return payload.Token is { Length: TokenLength } token && Base64Url.IsValid(token)
            ? new PayloadRead(PayloadReadStatus.Read, "read", token)
            : new PayloadRead(PayloadReadStatus.Undeliverable, "payload_invalid", null);
    }

    /// <summary>The key id of a Data Protection payload, or null when the header is not one.</summary>
    internal static Guid? KeyId(byte[] payload) =>
        payload.Length >= 20 && BinaryPrimitives.ReadUInt32BigEndian(payload) == MagicHeader ? new Guid(payload.AsSpan(4, 16)) : null;
}
