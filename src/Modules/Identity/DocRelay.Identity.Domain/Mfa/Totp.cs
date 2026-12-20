using System.Security.Cryptography;
using System.Text;

namespace DocRelay.Identity.Domain.Mfa;

/// <summary>
/// RFC 6238 time-based one-time passwords (I04 design §5.3): HMAC-SHA1, 30-second steps, 6 digits, a 160-bit secret.
/// Framework primitives only (D2). <see cref="Match"/> accepts the current step and one step on either side (≤ 90 s),
/// computes and compares all three candidates without an early exit, and returns the matched step; whether that step
/// may still take effect (replay prevention) is decided by the caller's conditional update, never here.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;
    public const int SecretBytes = 20;
    public const int Tolerance = 1;

    /// <summary>The step of an instant (the database clock).</summary>
    public static long StepAt(DateTimeOffset now) => now.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>A new random secret.</summary>
    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    /// <summary>The code of one step with <paramref name="digits"/> digits (RFC 4226 dynamic truncation).</summary>
    public static string Code(ReadOnlySpan<byte> secret, long step, int digits = Digits)
    {
        if (digits is < 6 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(digits));
        }

        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
#pragma warning disable CA5350 // RFC 6238 authenticator compatibility: HMAC-SHA1 as a keyed PRF (its collision weakness does not apply)
        HMACSHA1.HashData(secret, counter, hash);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        var modulus = 1;
        for (var i = 0; i < digits; i++)
        {
            modulus *= 10;
        }

        return (binary % modulus).ToString("D" + digits, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The step (current ± <see cref="Tolerance"/>) whose code equals <paramref name="code"/>, or null. All candidates are
    /// computed and compared in constant time; when two steps match (only by coincidence), the later one is returned.
    /// </summary>
    public static long? Match(ReadOnlySpan<byte> secret, string code, long currentStep)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!SecondFactorShape.IsTotp(code))
        {
            return null;
        }

        var presented = Encoding.ASCII.GetBytes(code);
        long? matched = null;
        for (var delta = -Tolerance; delta <= Tolerance; delta++)
        {
            var candidate = Encoding.ASCII.GetBytes(Code(secret, currentStep + delta));
            if (CryptographicOperations.FixedTimeEquals(candidate, presented))
            {
                matched = currentStep + delta;
            }
        }

        return matched;
    }

    /// <summary>
    /// The Key URI (<c>otpauth://totp/…</c>) for authenticator apps: issuer DocRelay, the account's email as the label,
    /// both percent-encoded; the secret in RFC 4648 base32 without padding.
    /// </summary>
    public static string KeyUri(ReadOnlySpan<byte> secret, string accountLabel)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountLabel);
        const string issuer = "DocRelay";
        return $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(accountLabel)}"
               + $"?secret={Base32.Encode(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
    }
}

/// <summary>RFC 4648 base32 (uppercase, no padding), for the Key URI only.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var output = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            output.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return output.ToString();
    }
}
