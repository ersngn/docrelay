using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>
/// The business session cookie <c>__Host-dr-business</c> (I02, ADR-015 A8.1): HttpOnly, Secure, SameSite=Lax, Path=/,
/// no Domain (the <c>__Host-</c> prefix rules). Its value is the session handle protected with the API key ring under the
/// purpose <see cref="Purpose"/>: forged or garbage values are rejected without a database lookup. A persistent cookie
/// (remember-me) expires with the session's absolute lifetime; otherwise it is a browser-session cookie. Deletion writes
/// the same attributes, expired.
/// </summary>
public sealed class BusinessSessionCookie(IDataProtectionProvider dataProtection)
{
    public const string Name = "__Host-dr-business";

    public const string Purpose = "DocRelay.Identity.BusinessSession.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    public void Append(HttpResponse response, string handle, DateTimeOffset? expires)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrEmpty(handle);
        response.Cookies.Append(Name, _protector.Protect(handle), Options(expires));
    }

    public static void Delete(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Cookies.Delete(Name, Options(expires: null));
    }

    /// <summary>The handle in the request's cookie, or null when it is absent or fails the Data Protection check.</summary>
    public string? ReadHandle(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value) || value.Length > 1024)
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static CookieOptions Options(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        Expires = expires,
        IsEssential = true,
    };
}
