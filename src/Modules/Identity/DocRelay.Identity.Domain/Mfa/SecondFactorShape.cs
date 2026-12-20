using System.Buffers.Text;
using System.Security.Cryptography;

namespace DocRelay.Identity.Domain.Mfa;

/// <summary>
/// The two accepted second-factor shapes (I04 design §5.5, §7): a TOTP is exactly 6 ASCII digits; a recovery code is
/// exactly 12 Base64URL characters (9 random bytes, 72 bits), case-sensitive and taken exactly as issued — no folding,
/// mapping or separator removal (<c>-</c> and <c>_</c> belong to the alphabet).
/// </summary>
public static class SecondFactorShape
{
    public const int RecoveryCodeLength = 12;
    public const int RecoveryCodeBytes = 9;
    public const int RecoveryCodesPerEnrolment = 10;

    public static bool IsTotp(string? code) => code is { Length: Totp.Digits } && code.All(static c => c is >= '0' and <= '9');

    public static bool IsRecoveryCode(string? code) =>
        code is { Length: RecoveryCodeLength } && code.All(static c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');

    /// <summary>A new recovery code: 9 bytes from the CSPRNG as unpadded Base64URL (no modulo bias).</summary>
    public static string NewRecoveryCode() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RecoveryCodeBytes));
}
