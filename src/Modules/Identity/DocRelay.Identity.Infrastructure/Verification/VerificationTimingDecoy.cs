using System.Security.Cryptography;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Outbound;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// The CPU work of an issuance (a keyed digest and a payload encryption), done and discarded on the paths that issue
/// nothing. It narrows the obvious timing difference; it adds no delay and is not a constant-time guarantee.
/// </summary>
public sealed class VerificationTimingDecoy(VerificationTokenKeys keys, OutboundMessageProtector protector) : IEnumerationDecoy
{
    public void Run()
    {
        Span<byte> secret = stackalloc byte[48];
        RandomNumberGenerator.Fill(secret);
        _ = HMACSHA256.HashData(keys.Active, secret);
        _ = protector.Protect(
            new OutboundBinding(Guid.CreateVersion7(), OutboundMessageKinds.EmailVerification, "decoy@invalid", "en", DateTimeOffset.UnixEpoch),
            new OutboundPayload(Convert.ToBase64String(secret), Guid.Empty));
        CryptographicOperations.ZeroMemory(secret);
    }
}
