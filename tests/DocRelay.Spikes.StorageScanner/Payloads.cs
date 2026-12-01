using System.Security.Cryptography;
using System.Text;

namespace DocRelay.Spikes.StorageScanner;

/// <summary>Synthetic payloads only. No customer data, no real malware.</summary>
internal static class Payloads
{
    /// <summary>A synthetic "clean" document: random bytes behind a fixed, harmless text header.</summary>
    public static byte[] Clean(string label, int size = 4096)
    {
        var bytes = RandomNumberGenerator.GetBytes(size);
        var header = Encoding.ASCII.GetBytes($"DocRelay D01 synthetic fixture {label}\n");
        header.CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>
    /// The standard, harmless EICAR antivirus test string (https://www.eicar.org). It is assembled at
    /// runtime from parts so that the repository never contains the literal file, and it is never written
    /// to disk by the tests.
    /// </summary>
    public static byte[] Eicar() => Encoding.ASCII.GetBytes(
        string.Concat(@"X5O!P%@AP[4\PZX54(P^)7CC)7}$", "EICAR-STANDARD-ANTIVIRUS-TEST-FILE", "!$H+H*"));

    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
