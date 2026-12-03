using System.Security.Cryptography;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// A new security stamp in ASP.NET Core Identity's own format: 20 cryptographically random bytes, RFC 4648 base32
/// (32 characters, no padding), as <c>UserManager</c> generates internally. Opaque; compared only for equality.
/// </summary>
internal static class SecurityStamps
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string New()
    {
        Span<byte> bytes = stackalloc byte[20];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[32];
        var buffer = 0;
        var bits = 0;
        var index = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                chars[index++] = Alphabet[(buffer >> (bits - 5)) & 31];
                bits -= 5;
            }
        }

        return new string(chars);
    }
}
