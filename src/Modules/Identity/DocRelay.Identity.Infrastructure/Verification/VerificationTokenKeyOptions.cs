namespace DocRelay.Identity.Infrastructure.Verification;

/// <summary>
/// Versioned HMAC-SHA256 keys for persistent verification-token digests (owner decisions D6/D9; section
/// <c>Identity:VerificationTokens</c>). Supplied by the deployment secret store; never committed or logged. Every
/// digest records its key version, so an older key stays usable for verification until its tokens expire
/// (rotation: add version N+1, switch <see cref="ActiveKeyVersion"/>, remove N after the token lifetime).
/// </summary>
public sealed class VerificationTokenKeyOptions
{
    public const string SectionName = "Identity:VerificationTokens";

    public int ActiveKeyVersion { get; set; }

    /// <summary>Key version (decimal string) → Base64 key material of at least 32 bytes.</summary>
    public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
}
