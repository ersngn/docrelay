using DocRelay.Identity.Domain.Verification;
using DocRelay.Identity.Infrastructure.Verification;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Identity;

/// <summary>
/// The unchanged wire and persisted formats (ADR-015 Amendment A4, D6 refinement). The vectors were computed with an
/// independent implementation (Python hmac/hashlib) from the documented algorithm: base64url(account id big-endian ‖
/// secret), and HMAC-SHA256 over "docrelay:email-verification:v1" 0x00 "EmailConfirmation" 0x00 ‖ account id ‖ key
/// version (int32 BE) ‖ issued ms (int64 BE) ‖ expires ms (int64 BE) ‖ secret. A token issued before the refactoring
/// therefore still verifies after it.
/// </summary>
public sealed class VerificationTokenFormatTests
{
    private static readonly Guid Account = Guid.Parse("0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b");
    private const string Token = "AZChssPUfl-KmwwdLj9KW2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn-AgYKD";
    private const string ConfirmDigest = "Uc9upfmQo22vXLhq1uOvBt0kuFZ1pnKkh6gWfq6ZMe0";
    private const string ResetPasswordDigest = "ijXguz9mO13yjyh-7dkI-Ra98vAtmqYtxisV6p7QLpc";
    private const string StoredValue = "v2.3.1800000000123.1800086400123.a." + ConfirmDigest + ".1799999000000-1800000000123";

    private static VerificationTokenService Service(int active = 3, params int[] versions)
    {
        var options = new VerificationTokenKeyOptions { ActiveKeyVersion = active };
        foreach (var version in versions.Length == 0 ? [3] : versions)
        {
            options.Keys[version.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                Convert.ToBase64String(version == 3 ? Enumerable.Range(0, 32).Select(static i => (byte)i).ToArray() : new byte[32]);
        }

        return new VerificationTokenService(new VerificationTokenKeys(Options.Create(options)));
    }

    private static VerificationTokenState State(string digest, int keyVersion = 3, bool consumed = false) => new(
        new VerificationCredential(keyVersion, digest),
        DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_123),
        DateTimeOffset.FromUnixTimeMilliseconds(1_800_086_400_123),
        consumed,
        [DateTimeOffset.FromUnixTimeMilliseconds(1_799_999_000_000), DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_123)]);

    [Fact]
    public void A_known_token_verifies_against_its_known_digest()
    {
        Assert.True(Service().TryReadAccountId(Token, out var account));
        Assert.Equal(Account, account);
        Assert.True(Service().Verify(Token, Account, State(ConfirmDigest)));
    }

    [Fact]
    public void The_digest_binds_purpose_account_key_and_times()
    {
        var service = Service();
        Assert.False(service.Verify(Token, Account, State(ResetPasswordDigest))); // another purpose
        Assert.False(service.Verify(Token, Guid.Parse("0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5c"), State(ConfirmDigest))); // another account
        Assert.False(service.Verify(Token, Account, State(ConfirmDigest) with { ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(1_900_000_000_000) }));
        Assert.False(service.Verify(Token, Account, State(ConfirmDigest) with { IssuedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_124) }));
        Assert.False(service.Verify(Token, Account, State(ConfirmDigest, keyVersion: 4))); // unknown key version
        Assert.False(service.Verify(Token[..63] + "A", Account, State(ConfirmDigest))); // another secret
    }

    [Fact]
    public void Rotation_keeps_older_keys_for_verification_and_issues_with_the_active_one()
    {
        var rotated = Service(4, 3, 4);
        Assert.True(rotated.Verify(Token, Account, State(ConfirmDigest)));

        var plan = new IssuancePlan(DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000), DateTimeOffset.FromUnixTimeMilliseconds(1_800_086_400_000),
            [DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000)]);
        var issued = rotated.Issue(Account, plan);
        Assert.Equal(4, issued.State.Credential.KeyVersion);
        Assert.Equal(VerificationTokenService.TokenLength, issued.Token.Length);
        Assert.True(rotated.Verify(issued.Token, Account, issued.State));
        Assert.Equal(plan.ExpiresAt, issued.ExpiresAt);
        Assert.NotEqual(issued.Token, rotated.Issue(Account, plan).Token); // fresh randomness every time
        Assert.DoesNotContain(issued.Token, issued.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_v2_state_round_trips_byte_for_byte()
    {
        var parsed = VerificationTokenStateCodec.Parse(StoredValue);

        Assert.Equal(StoredTokenStatus.Readable, parsed.Status);
        var expected = State(ConfirmDigest);
        Assert.Equal((expected.Credential, expected.IssuedAt, expected.ExpiresAt, expected.Consumed),
            (parsed.State!.Credential, parsed.State.IssuedAt, parsed.State.ExpiresAt, parsed.State.Consumed));
        Assert.Equal(expected.Issuances, parsed.State.Issuances);
        Assert.Equal(StoredValue, VerificationTokenStateCodec.Format(parsed.State));
        Assert.Equal(StoredValue.Replace(".a.", ".c.", StringComparison.Ordinal), VerificationTokenStateCodec.Format(parsed.State.Consume()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1.3.1800000000123.1800086400123.a.digest")]                       // earlier format
    [InlineData("v2.3.1800000000123.1800086400123.a.digest")]                       // missing history
    [InlineData("v2.3.1800000000123.1800086400123.a.digest.1.2")]                   // extra field
    [InlineData("v2.3.1800000000123.1800086400123.a..1800000000123")]              // empty digest
    [InlineData("v2.3.1800000000123.1800086400123.x.digest.1800000000123")]        // unknown status
    [InlineData("v2.-3.1800000000123.1800086400123.a.digest.1800000000123")]       // sign
    [InlineData("v2.3. 1800000000123.1800086400123.a.digest.1800000000123")]       // whitespace
    [InlineData("v2.3.1800000000123.1800086400123.a.digest.")]                     // empty history
    [InlineData("v2.3.1800000000123.1800086400123.a.digest.1800000000123--1")]     // malformed history
    public void Anything_else_is_unreadable_not_missing(string? value) =>
        Assert.Equal(StoredTokenStatus.Unreadable, VerificationTokenStateCodec.Parse(value).Status);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AZChssPUfl-KmwwdLj9KW2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn-AgYK")]   // 63 characters
    [InlineData("AZChssPUfl-KmwwdLj9KW2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn-AgYK=")]  // padding
    [InlineData("AZChssPUfl+KmwwdLj9KW2RlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn/AgYKD")]  // base64, not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAGRlZmdoaWprbG1ub3BxcnN0dXZ3eHl6e3x9fn-AgYKD")]  // empty account id
    public void Malformed_tokens_name_no_account(string? token) => Assert.False(Service().TryReadAccountId(token, out _));
}
