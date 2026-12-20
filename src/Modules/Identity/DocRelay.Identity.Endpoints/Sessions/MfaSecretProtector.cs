using System.Security.Cryptography;
using DocRelay.Identity.Application.Mfa;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>
/// TOTP secrets under the API Data Protection ring (A8.5; I04 design §5.4): purposes
/// <c>DocRelay.Identity.Mfa.TotpSecret.v1</c> and the user id, so a protected secret copied to another account does not
/// unprotect. An unprotect failure (a key revoked or lost) is a refusal, logged at Error with the type only — never a
/// bypass and never counted against the user. Data Protection keys must never be purged while such a secret exists.
/// </summary>
public sealed partial class MfaSecretProtector(IDataProtectionProvider dataProtection, ILogger<MfaSecretProtector> logger) : IMfaSecretProtector
{
    public const string Purpose = "DocRelay.Identity.Mfa.TotpSecret.v1";

    public byte[] Protect(Guid userId, byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return For(userId).Protect(secret);
    }

    public byte[]? TryUnprotect(Guid userId, byte[] protectedSecret)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        try
        {
            return For(userId).Unprotect(protectedSecret);
        }
        catch (CryptographicException error)
        {
            LogUnprotectFailed(logger, error.GetType().Name);
            return null;
        }
    }

    private IDataProtector For(Guid userId) => dataProtection.CreateProtector(Purpose, userId.ToString("N"));

    [LoggerMessage(EventId = 44110, Level = LogLevel.Error, Message = "An MFA secret could not be unprotected ({ErrorType}); TOTP refused for the account (not counted)")]
    private static partial void LogUnprotectFailed(ILogger logger, string errorType);
}

