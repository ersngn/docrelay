using System.Globalization;

namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>
/// Pure, offline-testable tampering of a SigV4 presigned URL (RV-13.4, RV-13.5). It works on an in-memory copy
/// and never logs the URL. Each mutation changes exactly one signed element, so the paired positive control
/// (the unmodified grant) isolates the cause.
/// </summary>
public static class GrantTamper
{
    public static Uri Apply(Uri url, GrantMutation mutation, string? value, Uri? donor)
    {
        if (mutation == GrantMutation.None)
        {
            return url;
        }

        var builder = new UriBuilder(url);
        var query = ParseQuery(builder.Query);
        switch (mutation)
        {
            case GrantMutation.SwapKey:
                builder.Path = "/" + string.Join('/', Required(value).Split('/').Select(Uri.EscapeDataString));
                break;
            case GrantMutation.SwapBucketHost:
                var labels = builder.Host.Split('.', 2);
                builder.Host = $"{Required(value)}.{labels[1]}";
                break;
            case GrantMutation.SwapVersionId:
                Set(query, "versionId", Uri.EscapeDataString(Required(value)));
                break;
            case GrantMutation.RemoveVersionId:
                query.RemoveAll(p => p.Key == "versionId");
                break;
            case GrantMutation.AlterSignature:
                var signature = Get(query, "X-Amz-Signature");
                Set(query, "X-Amz-Signature", signature[..^1] + (signature[^1] == '0' ? '1' : '0'));
                break;
            case GrantMutation.AlterDate:
                var date = DateTime.ParseExact(Get(query, "X-Amz-Date"), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                Set(query, "X-Amz-Date", date.AddSeconds(1).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
                break;
            case GrantMutation.AlterExpires:
                var expires = int.Parse(Get(query, "X-Amz-Expires"), CultureInfo.InvariantCulture);
                Set(query, "X-Amz-Expires", (expires + 60).ToString(CultureInfo.InvariantCulture));
                break;
            case GrantMutation.AlterSignedHeaders:
                Set(query, "X-Amz-SignedHeaders", "host");
                break;
            case GrantMutation.AddUploadsSubresource:
                Set(query, "uploads", string.Empty);
                break;
            case GrantMutation.SwapCredentialFromDonor:
                ArgumentNullException.ThrowIfNull(donor);
                Set(query, "X-Amz-Credential", Get(ParseQuery(donor.Query), "X-Amz-Credential"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        builder.Query = string.Join('&', query.Select(p => p.Key == "uploads" && p.Value.Length == 0 ? p.Key : $"{p.Key}={p.Value}"));
        return builder.Uri;
    }

    /// <summary>Signed header NAMES of a grant (RV-06.1 evidence: names only, never values).</summary>
    public static IReadOnlyList<string> SignedHeaderNames(Uri url) =>
        Uri.UnescapeDataString(Get(ParseQuery(url.Query), "X-Amz-SignedHeaders")).Split(';', StringSplitOptions.RemoveEmptyEntries);

    private static List<KeyValuePair<string, string>> ParseQuery(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part =>
            {
                var i = part.IndexOf('=', StringComparison.Ordinal);
                return i < 0 ? new KeyValuePair<string, string>(part, string.Empty) : new(part[..i], part[(i + 1)..]);
            })
            .ToList();

    private static string Get(List<KeyValuePair<string, string>> query, string key) =>
        query.FirstOrDefault(p => p.Key == key) is { Key: not null } pair && pair.Key == key
            ? pair.Value
            : throw new InvalidOperationException($"grant has no {key} parameter");

    private static void Set(List<KeyValuePair<string, string>> query, string key, string value)
    {
        var index = query.FindIndex(p => p.Key == key);
        if (index < 0)
        {
            query.Add(new(key, value));
        }
        else
        {
            query[index] = new(key, value);
        }
    }

    private static string Required(string? value) =>
        string.IsNullOrEmpty(value) ? throw new ArgumentException("mutation value required") : value;
}
