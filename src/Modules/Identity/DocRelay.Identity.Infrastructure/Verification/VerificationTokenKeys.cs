using System.Globalization;
using Microsoft.Extensions.Options;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// The verification-token key ring, read on first use. Any malformed entry, a key shorter than 32 bytes or a missing
/// active version makes it not ready (fail closed); it never falls back to a generated key.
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

            if (string.IsNullOrEmpty(material))
            {
                return null; // an entry without material (for example an empty setting) is malformed, not a crash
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
