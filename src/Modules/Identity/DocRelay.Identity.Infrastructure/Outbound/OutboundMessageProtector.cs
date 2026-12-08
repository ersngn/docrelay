using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// Encrypts outbound payloads with ASP.NET Core Data Protection (owner decision D9), purpose
/// <see cref="Purpose"/> plus the row's <see cref="OutboundBinding"/> as sub-purposes (payload contract v2). The key
/// directory must already exist (fail closed: not ready).
/// <list type="bullet">
/// <item><b>API (producer):</b> the key ring is checked once, on first use; Data Protection may create the first key
/// there, which is the API's responsibility.</item>
/// <item><b>Relay (Worker, I01-T04, ADR-015 Amendment A7):</b> <see cref="ForRelay"/> opens the same ring without ever
/// generating a key. It is ready only when the directory holds at least one unexpired, unrevoked key and a round trip
/// with the existing default key works; readiness is re-evaluated after an interval or on demand. A readable ring does
/// not prove it is the API's ring: a wrong but populated ring is ready, and its payloads fail to decrypt.</item>
/// </list>
/// </summary>
public sealed class OutboundMessageProtector : IDisposable
{
    public const string ApplicationName = "DocRelay.Identity.OutboundMessages";
    public const string Purpose = "DocRelay.Identity.OutboundMessage.v2";
    public const int PayloadVersion = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] Probe = Encoding.UTF8.GetBytes("readiness");

    private readonly string? _keyDirectory;
    private readonly bool _relay;
    private readonly long _recheckMilliseconds;
    private readonly Lock _gate = new();
    private KeyRingState? _state;
    private long _checkedAt;
    private bool _disposed;

    public OutboundMessageProtector(IOptions<OutboundProtectionOptions> options)
        : this(options?.Value.KeyDirectory, relay: false, recheck: Timeout.InfiniteTimeSpan)
    {
    }

    private OutboundMessageProtector(string? keyDirectory, bool relay, TimeSpan recheck)
    {
        _keyDirectory = keyDirectory;
        _relay = relay;
        _recheckMilliseconds = recheck == Timeout.InfiniteTimeSpan ? long.MaxValue : (long)recheck.TotalMilliseconds;
    }

    /// <summary>The relay's read-only view of the API's key ring (no key generation; re-checked every <paramref name="recheck"/>).</summary>
    public static OutboundMessageProtector ForRelay(OutboundProtectionOptions options, TimeSpan recheck)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(recheck, TimeSpan.Zero);
        return new OutboundMessageProtector(options.KeyDirectory, relay: true, recheck);
    }

    public bool IsReady => Current(force: false) is not null;

    /// <summary>Re-evaluates readiness now (the relay calls it when a payload's key is not in the ring).</summary>
    public bool CheckReadyNow() => Current(force: true) is not null;

    /// <summary>Whether the ring holds a key with this id (relay mode; false when not ready).</summary>
    public bool HasKey(Guid keyId) => Current(force: false)?.KeyManager?.GetAllKeys().Any(k => k.KeyId == keyId) == true;

    public byte[] Protect(OutboundBinding binding, OutboundPayload payload)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(payload);
        var protector = Current(force: false)?.Protector ?? throw new InvalidOperationException("Outbound payload protection is not configured.");
        return protector.CreateProtector(binding.Purposes()).Protect(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
    }

    /// <summary>For the relay (I01-T04): decrypts only with the exact binding of the row; any mismatch throws.</summary>
    public OutboundPayload Unprotect(OutboundBinding binding, byte[] protectedPayload)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(protectedPayload);
        var protector = Current(force: false)?.Protector ?? throw new InvalidOperationException("Outbound payload protection is not configured.");
        return JsonSerializer.Deserialize<OutboundPayload>(protector.CreateProtector(binding.Purposes()).Unprotect(protectedPayload), Json)
            ?? throw new CryptographicException("The outbound payload is empty.");
    }

    /// <summary>Releases the relay's key-ring services (the host disposes the singleton at shutdown).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _state?.Owner?.Dispose();
            _state = null;
        }
    }

    private KeyRingState? Current(bool force)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            var now = Environment.TickCount64;
            if (force || _checkedAt == 0 || (_recheckMilliseconds != long.MaxValue && now - _checkedAt >= _recheckMilliseconds))
            {
                var previous = _state;
                _state = _relay ? OpenForRelay(_keyDirectory) : OpenForProducer(_keyDirectory);
                _checkedAt = Math.Max(now, 1);
                previous?.Owner?.Dispose(); // the relay uses the protector on one thread, after this call returns
            }

            return _state;
        }
    }

    private static bool IsUsableDirectory(string? keyDirectory) =>
        // The directory must already exist: Data Protection would otherwise create it (a mistyped path or an unmounted
        // volume would silently become a new, unshared key ring).
        !string.IsNullOrWhiteSpace(keyDirectory) && Path.IsPathFullyQualified(keyDirectory) && Directory.Exists(keyDirectory);

    private static KeyRingState? OpenForProducer(string? keyDirectory)
    {
        if (!IsUsableDirectory(keyDirectory))
        {
            return null;
        }

        try
        {
            var provider = DataProtectionProvider.Create(new DirectoryInfo(keyDirectory!), static b => b.SetApplicationName(ApplicationName));
            var protector = provider.CreateProtector(Purpose);
            return RoundTrips(protector) ? new KeyRingState(protector, KeyManager: null, Owner: null) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    private static KeyRingState? OpenForRelay(string? keyDirectory)
    {
        if (!IsUsableDirectory(keyDirectory))
        {
            return null;
        }

        try
        {
            var services = new ServiceCollection();
            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory!))
                .SetApplicationName(ApplicationName)
                .DisableAutomaticKeyGeneration();
            var provider = services.BuildServiceProvider();
            try
            {
                var keyManager = provider.GetRequiredService<IKeyManager>();
                var now = DateTimeOffset.UtcNow;
                var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);
                if (keyManager.GetAllKeys().Any(k => !k.IsRevoked && k.ActivationDate <= now && k.ExpirationDate > now) && RoundTrips(protector))
                {
                    var ready = new KeyRingState(protector, keyManager, provider);
                    provider = null; // owned by the state from here
                    return ready;
                }

                return null;
            }
            finally
            {
                provider?.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    // Readiness probe: the key ring must be usable now, not at the first registration.
    private static bool RoundTrips(IDataProtector protector) => protector.Unprotect(protector.Protect(Probe)).AsSpan().SequenceEqual(Probe);

    private sealed record KeyRingState(IDataProtector Protector, IKeyManager? KeyManager, IDisposable? Owner);
}
