using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocRelay.Identity.Infrastructure.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Configuration;

/// <summary>
/// The validated token-digest keys. Invalid or missing configuration makes the keys <b>not ready</b> (the dependent
/// operations answer 503 before any account lookup); key material is never logged or echoed in an error.
/// </summary>
public sealed class VerificationTokenKeys
{
    private const int MinimumKeyBytes = 32;
    private readonly Lazy<(int Active, IReadOnlyDictionary<int, byte[]> Keys)?> _keys;

    public VerificationTokenKeys(IOptions<VerificationTokenKeyOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _keys = new Lazy<(int, IReadOnlyDictionary<int, byte[]>)?>(() => Load(options.Value));
    }

    public bool IsReady => _keys.Value is not null;

    public int ActiveVersion => _keys.Value?.Active ?? throw new InvalidOperationException("Verification token keys are not configured.");

    public byte[] Active => _keys.Value is { } k ? k.Keys[k.Active] : throw new InvalidOperationException("Verification token keys are not configured.");

    public bool TryGet(int version, out byte[] key)
    {
        if (_keys.Value is { } k && k.Keys.TryGetValue(version, out var found))
        {
            key = found;
            return true;
        }

        key = [];
        return false;
    }

    private static (int, IReadOnlyDictionary<int, byte[]>)? Load(VerificationTokenKeyOptions options)
    {
        var keys = new Dictionary<int, byte[]>();
        foreach (var (version, material) in options.Keys)
        {
            if (!int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v < 1)
            {
                return null;
            }

            var buffer = new byte[material.Length];
            if (!Convert.TryFromBase64String(material, buffer, out var written) || written < MinimumKeyBytes)
            {
                return null;
            }

            keys[v] = buffer[..written];
        }

        return options.ActiveKeyVersion >= 1 && keys.ContainsKey(options.ActiveKeyVersion) ? (options.ActiveKeyVersion, keys) : null;
    }
}

/// <summary>The decrypted outbound payload contract v2, shared by the API producer and the future Worker consumer.</summary>
public sealed record OutboundPayload(string Token, Guid UserId)
{
    public override string ToString() => $"{nameof(OutboundPayload)} {{ redacted }}";
}

/// <summary>
/// The outbound row values a protected payload is bound to (CR-I01-03): all of them are columns the relay can read
/// (<c>docrelay_mailer</c> SELECT), so it can verify the binding without any new grant. The intended account is bound
/// through the message id (the row's <c>user_id</c> is fixed by the producer under RLS and the relay cannot change it)
/// and is also carried inside the payload.
/// </summary>
public sealed record OutboundBinding(Guid MessageId, string Kind, string RecipientEmail, string Locale, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(OutboundBinding)} {{ redacted }}";

    /// <summary>Data Protection sub-purposes: decryption succeeds only with exactly these values.</summary>
    internal string[] Purposes() =>
    [
        MessageId.ToString("D"),
        Kind,
        RecipientEmail,
        Locale,
        ExpiresAt.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
    ];
}

/// <summary>
/// Encrypts outbound payloads with ASP.NET Core Data Protection under an explicit application name and purpose.
/// <list type="bullet">
/// <item>Contract v2: <see cref="ApplicationName"/> + <see cref="Purpose"/> + sub-purposes from the row's
/// <see cref="OutboundBinding"/> (message id, kind, recipient, locale, expiry in ms) + UTF-8 JSON
/// <c>{"token":"…","userId":"…"}</c>. A payload copied to another message, or a row whose recipient, kind, locale or
/// expiry differs, does not decrypt. The <c>key_version</c> column records <see cref="PayloadVersion"/> (the contract
/// version, not a Data Protection key id; the key ring identifies its own keys inside the protected bytes).</item>
/// <item>Key ring: the configured, existing directory only (<see cref="OutboundProtectionOptions"/>); a missing,
/// relative, non-existent or unusable directory leaves the protector not ready (it is never created implicitly). There is no plaintext or ephemeral fallback.</item>
/// <item>Rotation: Data Protection keeps retired keys for decryption, so unexpired queued payloads stay readable;
/// a payload whose key was removed fails to decrypt and the relay dead-letters it (I01-T04).</item>
/// </list>
/// </summary>
public sealed class OutboundMessageProtector
{
    public const string ApplicationName = "DocRelay.Identity.OutboundMessages";
    public const string Purpose = "DocRelay.Identity.OutboundMessage.v2";
    public const int PayloadVersion = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lazy<IDataProtector?> _protector;

    public OutboundMessageProtector(IOptions<OutboundProtectionOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _protector = new Lazy<IDataProtector?>(() => Create(options.Value.KeyDirectory));
    }

    public bool IsReady => _protector.Value is not null;

    public byte[] Protect(OutboundBinding binding, OutboundPayload payload)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(payload);
        var protector = _protector.Value ?? throw new InvalidOperationException("Outbound payload protection is not configured.");
        return protector.CreateProtector(binding.Purposes()).Protect(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
    }

    /// <summary>
    /// For the relay (I01-T04) and tests, with the binding read from the row being delivered: fails
    /// (CryptographicException) for a payload of another message, a changed recipient, kind, locale or expiry, a wrong
    /// purpose or key ring, or tampering.
    /// </summary>
    public OutboundPayload Unprotect(OutboundBinding binding, byte[] protectedPayload)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(protectedPayload);
        var protector = _protector.Value ?? throw new InvalidOperationException("Outbound payload protection is not configured.");
        return JsonSerializer.Deserialize<OutboundPayload>(protector.CreateProtector(binding.Purposes()).Unprotect(protectedPayload), Json)
            ?? throw new CryptographicException("The outbound payload is empty.");
    }

    private static IDataProtector? Create(string? keyDirectory)
    {
        // The directory must already exist: Data Protection would otherwise create it (a mistyped path or an unmounted
        // volume would silently become a new, unshared key ring; independent security review S1).
        if (string.IsNullOrWhiteSpace(keyDirectory) || !Path.IsPathFullyQualified(keyDirectory) || !Directory.Exists(keyDirectory))
        {
            return null;
        }

        try
        {
            var provider = DataProtectionProvider.Create(new DirectoryInfo(keyDirectory), static b => b.SetApplicationName(ApplicationName));
            var protector = provider.CreateProtector(Purpose);
            // Readiness probe: the key ring must be usable now, not at the first registration.
            var probe = Encoding.UTF8.GetBytes("readiness");
            return protector.Unprotect(protector.Protect(probe)).AsSpan().SequenceEqual(probe) ? protector : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Fail-closed readiness of the public Identity mutations, checked before any account-dependent processing.</summary>
public sealed class IdentityReadiness(VerificationTokenKeys keys, OutboundMessageProtector protector)
{
    /// <summary>Register and ResendVerification issue a token and write an encrypted payload.</summary>
    public bool CanIssueVerification => keys.IsReady && protector.IsReady;

    /// <summary>VerifyEmail only needs the digest keys.</summary>
    public bool CanVerify => keys.IsReady;
}
