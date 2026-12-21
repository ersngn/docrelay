using System.Globalization;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.Identity.Application.Abuse;
using Microsoft.AspNetCore.Http;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>
/// The canonical 429 of a refused admission (I04-SEC-01 §5.3): <c>Retry-After</c> of one second, recognized by reference
/// identity of <see cref="AccountAdmission.Refused"/>. Every other failure is left untouched.
/// </summary>
internal static class AdmissionRefusal
{
    public static void Mark(HttpContext http, Error error)
    {
        if (ReferenceEquals(error, AccountAdmission.Refused))
        {
            http.Response.Headers.RetryAfter = ((long)AccountAdmission.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }
    }
}
