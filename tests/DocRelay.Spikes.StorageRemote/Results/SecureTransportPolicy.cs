using System.Text.Json;

namespace DocRelay.Spikes.StorageRemote.Results;

/// <summary>
/// RV-12 support, CONFIGURATION INSPECTION ONLY (E-cfg): does a bucket policy contain an explicit Deny for all
/// principals and all S3 actions on the bucket and its objects when <c>aws:SecureTransport</c> is false? This is
/// never live rejection evidence: RV-12's real-provider test stays BLOCKED because it would send a signed grant
/// (with a session token) over plaintext HTTP. Policy simulation would be a third, separate evidence class
/// (SIMULATED_POLICY_EVALUATION).
/// </summary>
public static class SecureTransportPolicy
{
    public static bool DeniesInsecureTransport(string policyJson, string bucketName)
    {
        try
        {
            using var doc = JsonDocument.Parse(policyJson);
            if (!doc.RootElement.TryGetProperty("Statement", out var statements))
            {
                return false;
            }

            var list = statements.ValueKind == JsonValueKind.Array ? statements.EnumerateArray().ToList() : [statements];
            return list.Any(s => IsSecureTransportDeny(s, bucketName));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSecureTransportDeny(JsonElement s, string bucket)
    {
        if (!Is(s, "Effect", "Deny") || !AllPrincipals(s) || !Covers(s, "Action", a => a is "s3:*" or "*"))
        {
            return false;
        }

        var resources = Strings(s, "Resource");
        if (!resources.Contains($"arn:aws:s3:::{bucket}") || !resources.Contains($"arn:aws:s3:::{bucket}/*"))
        {
            return false;
        }

        return s.TryGetProperty("Condition", out var condition)
            && condition.TryGetProperty("Bool", out var b)
            && b.TryGetProperty("aws:SecureTransport", out var v)
            && (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.False ? "false" : null) == "false";
    }

    private static bool Is(JsonElement s, string name, string value) => s.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() == value;

    private static bool AllPrincipals(JsonElement s) =>
        s.TryGetProperty("Principal", out var p)
        && ((p.ValueKind == JsonValueKind.String && p.GetString() == "*")
            || (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("AWS", out var aws) && Strings(aws).Contains("*")));

    private static bool Covers(JsonElement s, string name, Func<string, bool> predicate) => Strings(s, name).Any(predicate);

    private static List<string> Strings(JsonElement s, string name) => s.TryGetProperty(name, out var v) ? Strings(v) : [];

    private static List<string> Strings(JsonElement v) =>
        v.ValueKind == JsonValueKind.String ? [v.GetString()!]
        : v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
        : [];
}
