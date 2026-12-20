using DocRelay.Identity.Application.Mfa;
using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Mfa;

/// <summary>
/// The fail-closed default of <see cref="IMfaSecretProtector"/> in compositions without the API Data Protection ring (the
/// Worker, tools): nothing can be protected, nothing unprotects. The API host replaces it with the ring-backed protector.
/// </summary>
public sealed class UnavailableMfaSecretProtector : IMfaSecretProtector
{
    public byte[] Protect(Guid userId, byte[] secret) => throw new InvalidOperationException("MFA secrets need the API Data Protection ring.");

    public byte[]? TryUnprotect(Guid userId, byte[] protectedSecret) => null;
}

/// <summary>
/// Recovery codes as salted PBKDF2 (the framework password hasher, its pinned default version and iteration count) over
/// <c>user id ‖ 0x00 ‖ code</c> (I04 design §5.5, OD-I04-8): no multi-target speed-up, no copy across accounts, and no
/// dependency on the Data Protection ring or any server key. <c>SuccessRehashNeeded</c> counts as a match.
/// </summary>
public sealed class RecoveryCodeHasher : IRecoveryCodeHasher
{
    private static readonly PasswordHasher<RecoveryCodeHasher> Hasher = new();

    public string Hash(Guid userId, string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return Hasher.HashPassword(this, Input(userId, code));
    }

    public bool Verify(Guid userId, string hash, string code)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(code);
        return Hasher.VerifyHashedPassword(this, hash, Input(userId, code)) is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;
    }

    private static string Input(Guid userId, string code) => userId.ToString("N") + "\0" + code;
}
