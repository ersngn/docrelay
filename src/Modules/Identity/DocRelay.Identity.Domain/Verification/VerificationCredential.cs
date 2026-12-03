namespace DocRelay.Identity.Domain.Verification;

/// <summary>
/// The opaque proof material of a verification token: the key version and the keyed digest that infrastructure
/// cryptography produces and checks. The domain never interprets it.
/// </summary>
public sealed record VerificationCredential(int KeyVersion, string Digest)
{
    public override string ToString() => $"{nameof(VerificationCredential)} {{ redacted }}";
}
