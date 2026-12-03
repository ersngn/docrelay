using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Infrastructure.Outbound;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// Issuing needs the token keys and the payload key ring; verifying needs only the keys. Checked before any lookup.
/// </summary>
public sealed class IdentityReadiness(VerificationTokenKeys keys, OutboundMessageProtector protector) : IVerificationReadiness
{
    public bool CanIssueVerification => keys.IsReady && protector.IsReady;

    public bool CanVerify => keys.IsReady;
}
