using DocRelay.Identity.Domain.Verification;

namespace DocRelay.Identity.Application.Verification;

/// <summary>
/// Verification-token cryptography (Infrastructure): the token format, secure randomness, the keyed digest, key versions
/// and the constant-time comparison. It holds no state and performs no persistence.
/// </summary>
public interface IVerificationTokenService
{
    /// <summary>The account a well-formed token names. It proves nothing by itself.</summary>
    bool TryReadAccountId(string? token, out Guid accountId);

    IssuedVerificationToken Issue(Guid accountId, IssuancePlan plan);

    /// <summary>Whether the token matches the stored state of this account (key version known, digest equal).</summary>
    bool Verify(string token, Guid accountId, VerificationTokenState state);
}
