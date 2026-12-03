using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using DocRelay.Identity.Application.Verification;
using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Accounts;
using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// Email-verification token cryptography (owner decision D6, refined by ADR-015 Amendment A4). Unchanged formats:
/// <list type="bullet">
/// <item><b>Token:</b> base64url(account id, 16 bytes big-endian ‖ 32 cryptographically random bytes) = 64 characters.
/// The account id is not secret; the random part provides the strength.</item>
/// <item><b>Digest:</b> HMAC-SHA256 with the active versioned key over the domain label, the email-confirmation purpose,
/// the account id, the key version, the issue and expiry times (ms) and the secret, so issue time and expiry cannot be
/// altered without invalidating it. Compared in constant time. The raw token is never stored.</item>
/// </list>
/// Stateless: it never persists or logs anything; buffers holding the secret are zeroed.
/// </summary>
public sealed class VerificationTokenService(VerificationTokenKeys keys) : IVerificationTokenService
{
    public const int TokenLength = 64;

    /// <summary>The framework's email-confirmation purpose, bound into every digest (purpose separation).</summary>
    public const string Purpose = UserManager<DocRelayUser>.ConfirmEmailTokenPurpose;

    private const int AccountIdBytes = 16;
    private const int SecretBytes = 32;
    private static readonly byte[] DomainLabel = Encoding.UTF8.GetBytes("docrelay:email-verification:v1");

    public bool TryReadAccountId(string? token, out Guid accountId)
    {
        accountId = Guid.Empty;
        if (!TryDecode(token, out var raw))
        {
            return false;
        }

        accountId = new Guid(raw.AsSpan(0, AccountIdBytes), bigEndian: true);
        CryptographicOperations.ZeroMemory(raw);
        return accountId != Guid.Empty;
    }

    public IssuedVerificationToken Issue(Guid accountId, IssuancePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var raw = new byte[AccountIdBytes + SecretBytes];
        try
        {
            accountId.TryWriteBytes(raw.AsSpan(0, AccountIdBytes), bigEndian: true, out _);
            RandomNumberGenerator.Fill(raw.AsSpan(AccountIdBytes));
            var keyVersion = keys.ActiveVersion;
            var digest = Digest(keys.Active, accountId, keyVersion, plan.IssuedAt, plan.ExpiresAt, raw.AsSpan(AccountIdBytes));
            var state = new VerificationTokenState(new VerificationCredential(keyVersion, digest), plan.IssuedAt, plan.ExpiresAt, false, plan.Issuances);
            return new IssuedVerificationToken(Base64Url.EncodeToString(raw), state);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    public bool Verify(string token, Guid accountId, VerificationTokenState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!TryDecode(token, out var raw))
        {
            return false;
        }

        try
        {
            if (new Guid(raw.AsSpan(0, AccountIdBytes), bigEndian: true) != accountId || !keys.TryGet(state.Credential.KeyVersion, out var key))
            {
                return false;
            }

            var expected = Digest(key, accountId, state.Credential.KeyVersion, state.IssuedAt, state.ExpiresAt, raw.AsSpan(AccountIdBytes));
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(state.Credential.Digest));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static bool TryDecode(string? token, out byte[] raw)
    {
        raw = [];
        if (token is not { Length: TokenLength })
        {
            return false;
        }

        var buffer = new byte[AccountIdBytes + SecretBytes];
        if (!Base64Url.IsValid(token, out var decodedLength) || decodedLength != buffer.Length
            || Base64Url.DecodeFromChars(token, buffer) != buffer.Length)
        {
            return false;
        }

        raw = buffer;
        return true;
    }

    private static string Digest(byte[] key, Guid accountId, int keyVersion, DateTimeOffset issuedAt, DateTimeOffset expiresAt, ReadOnlySpan<byte> secret)
    {
        var purposeBytes = Encoding.UTF8.GetBytes(Purpose);
        var input = new byte[DomainLabel.Length + 1 + purposeBytes.Length + 1 + 16 + 4 + 8 + 8 + secret.Length];
        var span = input.AsSpan();
        DomainLabel.CopyTo(span);
        span = span[(DomainLabel.Length + 1)..];
        purposeBytes.CopyTo(span);
        span = span[(purposeBytes.Length + 1)..];
        accountId.TryWriteBytes(span, bigEndian: true, out _);
        span = span[16..];
        BinaryPrimitives.WriteInt32BigEndian(span, keyVersion);
        BinaryPrimitives.WriteInt64BigEndian(span[4..], issuedAt.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64BigEndian(span[12..], expiresAt.ToUnixTimeMilliseconds());
        secret.CopyTo(span[20..]);
        var mac = HMACSHA256.HashData(key, input);
        CryptographicOperations.ZeroMemory(input);
        return Base64Url.EncodeToString(mac);
    }
}
