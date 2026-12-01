using System.Net;
using System.Text.RegularExpressions;

namespace DocRelay.Spikes.StorageScanner.Fixtures;

/// <summary>Reads the S3 error code (<c>&lt;Code&gt;</c>) of a raw HTTP response, so tests can tell a signature
/// rejection (SignatureDoesNotMatch) from an authorization or existence failure with the same status.</summary>
public static partial class S3Error
{
    public static async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        var body = request.Method == HttpMethod.Head ? "" : await response.Content.ReadAsStringAsync(ct);
        var match = CodeElement().Match(body);
        return (response.StatusCode, match.Success ? match.Groups[1].Value : null);
    }

    [GeneratedRegex("<Code>([^<]+)</Code>")]
    private static partial Regex CodeElement();
}
