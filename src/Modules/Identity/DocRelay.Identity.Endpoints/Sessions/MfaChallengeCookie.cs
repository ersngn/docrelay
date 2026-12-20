using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>
/// The second-factor challenge cookie <c>__Host-dr-mfa</c> (I04 design §5.6, ADR-015 A11): HttpOnly, Secure,
/// SameSite=Strict, Path=/, no Domain, <c>Max-Age</c> = the challenge lifetime. Its value is a random 256-bit binding
/// secret protected with the API ring under <see cref="Purpose"/>; only the secret's SHA-256 is stored with the challenge.
/// It never authenticates a request: it only binds a challenge to the browser that started it. Deleted after a success
/// or a terminal failure.
/// </summary>
public sealed class MfaChallengeCookie(IDataProtectionProvider dataProtection)
{
    public const string Name = "__Host-dr-mfa";

    public const string Purpose = "DocRelay.Identity.MfaChallenge.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    public void Append(HttpResponse response, byte[] bindingSecret, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(bindingSecret);
        response.Cookies.Append(Name, Convert.ToBase64String(_protector.Protect(bindingSecret)), Options(lifetime));
    }

    public static void Delete(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Cookies.Delete(Name, Options(lifetime: null));
    }

    /// <summary>The binding secret of the request's cookie, or null when it is absent or fails the Data Protection check.</summary>
    public byte[]? ReadSecret(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value) || value.Length > 1024)
        {
            return null;
        }

        try
        {
            var secret = _protector.Unprotect(Convert.FromBase64String(value));
            return secret.Length == 32 ? secret : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static CookieOptions Options(TimeSpan? lifetime) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        MaxAge = lifetime,
        IsEssential = true,
    };
}
