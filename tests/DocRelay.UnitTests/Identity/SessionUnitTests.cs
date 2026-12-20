using System.Buffers.Text;
using DocRelay.Identity.Domain.Accounts;
using DocRelay.Identity.Endpoints.Sessions;
using DocRelay.Identity.Infrastructure.Accounts;
using DocRelay.Identity.Infrastructure.Sessions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace DocRelay.UnitTests.Identity;

/// <summary>I02 units (ADR-015 A8): the sign-in decision, password verification, lifetimes, handles and the cookie.</summary>
public sealed class SessionUnitTests
{
    [Theory]
    [InlineData(true, true, true, false, SignInDecision.Session)]
    [InlineData(false, false, false, false, SignInDecision.Refuse)] // unknown
    [InlineData(true, false, false, false, SignInDecision.Refuse)]  // pending (no password)
    [InlineData(true, true, false, false, SignInDecision.Refuse)]   // wrong password
    [InlineData(true, true, false, true, SignInDecision.Refuse)]    // wrong password never reaches the second factor
    [InlineData(true, true, true, true, SignInDecision.SecondFactor)] // I04: a challenge, no session
    [InlineData(true, false, true, false, SignInDecision.Refuse)]   // a verified hash never helps a pending account
    public void Only_an_existing_confirmed_account_with_a_verified_password_signs_in_and_MFA_accounts_get_a_challenge(
        bool exists, bool confirmed, bool verified, bool mfaActive, SignInDecision expected)
    {
        Assert.Equal(expected, SignInPolicy.Decide(exists, confirmed, verified, mfaActive));
    }

    private sealed class CountingHasher : IPasswordHasher<DocRelayUser>
    {
        private readonly PasswordHasher<DocRelayUser> _inner = new();

        public int Hashes { get; private set; }

        public int Verifications { get; private set; }

        public string HashPassword(DocRelayUser user, string password)
        {
            Hashes++;
            return _inner.HashPassword(user, password);
        }

        public PasswordVerificationResult VerifyHashedPassword(DocRelayUser user, string hashedPassword, string providedPassword)
        {
            Verifications++;
            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    [Fact]
    public void Every_path_verifies_one_hash_and_the_synthetic_hash_is_created_once_and_never_accepts()
    {
        var hasher = new CountingHasher();
        var synthetic = new SyntheticPasswordHash();
        var verifier = new PasswordVerifier(hasher, synthetic);
        var real = new PasswordHasher<DocRelayUser>().HashPassword(new DocRelayUser(), "the right passphrase");

        Assert.False(verifier.Verify(null, "anything"));
        Assert.False(verifier.Verify("", "anything"));
        Assert.False(verifier.Verify(real, "a wrong passphrase"));
        Assert.True(verifier.Verify(real, "the right passphrase"));
        Assert.False(verifier.Verify("not a hash!", "the right passphrase")); // malformed stored value

        Assert.Equal(1, hasher.Hashes);         // the synthetic hash, lazily, once
        Assert.Equal(5, hasher.Verifications);  // every path, the malformed value included, verified exactly once
    }

    [Fact]
    public void Session_lifetimes_default_to_the_approved_values_and_unsafe_values_are_refused()
    {
        var defaults = new SessionOptions();
        Assert.Equal((TimeSpan.FromMinutes(30), TimeSpan.FromHours(8)), (defaults.IdleTimeout, defaults.AbsoluteLifetime));
        var validator = new SessionOptionsValidator();
        Assert.True(validator.Validate(null, defaults).Succeeded);
        Assert.True(validator.Validate(null, new SessionOptions { IdleTimeout = TimeSpan.FromHours(9) }).Failed);
        Assert.True(validator.Validate(null, new SessionOptions { AbsoluteLifetime = TimeSpan.FromDays(7) }).Failed);
        Assert.True(validator.Validate(null, new SessionOptions { IdleTimeout = TimeSpan.FromSeconds(10) }).Failed);
        Assert.True(validator.Validate(null, new SessionOptions { LastSeenRefresh = TimeSpan.FromHours(1) }).Failed);
    }

    [Fact]
    public void Only_a_32_byte_base64url_handle_has_a_stored_form()
    {
        var handle = Base64Url.EncodeToString(new byte[32]);
        Assert.Equal(32, SessionStore.HandleHash(handle)!.Length);
        Assert.Null(SessionStore.HandleHash(Base64Url.EncodeToString(new byte[31])));
        Assert.Null(SessionStore.HandleHash(Base64Url.EncodeToString(new byte[33])));
        Assert.Null(SessionStore.HandleHash("not base64url!"));
        Assert.Null(SessionStore.HandleHash(""));
        Assert.NotEqual(SessionStore.HandleHash(handle), SessionStore.StampHash(handle));
    }

    [Fact]
    public void The_cookie_is_host_only_secure_http_only_lax_and_its_value_is_protected_for_its_own_purpose()
    {
        var provider = new EphemeralDataProtectionProvider();
        var cookie = new BusinessSessionCookie(provider);
        var context = new DefaultHttpContext();

        cookie.Append(context.Response, "the-handle", expires: null);

        var header = context.Response.Headers.SetCookie.ToString();
        Assert.StartsWith(BusinessSessionCookie.Name + "=", header, StringComparison.Ordinal);
        foreach (var attribute in new[] { "secure", "samesite=lax", "httponly", "path=/" })
        {
            Assert.Contains(attribute, header, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("domain", header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires", header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("the-handle", header, StringComparison.Ordinal);

        var value = header.Split(';')[0][(BusinessSessionCookie.Name.Length + 1)..];
        Assert.Equal("the-handle", cookie.ReadHandle(Request(value)));
        Assert.Null(cookie.ReadHandle(Request(provider.CreateProtector("another purpose").Protect("the-handle"))));
        Assert.Null(cookie.ReadHandle(Request(value[..^2] + "xx")));
        Assert.Null(cookie.ReadHandle(Request(new string('a', 2000))));

        var deletion = new DefaultHttpContext();
        BusinessSessionCookie.Delete(deletion.Response);
        var deleted = deletion.Response.Headers.SetCookie.ToString();
        Assert.Contains("expires=Thu, 01 Jan 1970", deleted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", deleted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", deleted, StringComparison.OrdinalIgnoreCase);

        static HttpRequest Request(string value)
        {
            var request = new DefaultHttpContext().Request;
            request.Headers.Cookie = $"{BusinessSessionCookie.Name}={value}";
            return request;
        }
    }
}
