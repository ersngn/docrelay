using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// Encrypts outbound payloads with ASP.NET Core Data Protection (owner decision D9), purpose
/// <see cref="Purpose"/> plus the row's <see cref="OutboundBinding"/> as sub-purposes (payload contract v2). The key
/// directory must already exist; the key ring is checked once, on first use (fail closed: not ready).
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

    /// <summary>For the relay (I01-T04): decrypts only with the exact binding of the row; any mismatch throws.</summary>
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
        // volume would silently become a new, unshared key ring).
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
