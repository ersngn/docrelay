using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DocRelay.Spikes.StorageRemote.Manifest;

/// <summary>
/// Deterministic JSON canonicalization used for configuration hashes (H-13): object members sorted by ordinal
/// key, no insignificant whitespace, array order preserved, strings re-encoded with one escaping policy, numbers
/// kept as their literal text. Duplicate member names are rejected.
/// <para>
/// This is a FORMAT normalization only. It does not decide semantic policy equivalence: IAM may, for example,
/// return a single-element array as a string, or a URL-encoded document. Adapters must decode documents before
/// hashing, and any remaining difference is a mismatch that a human reviews. Changed policies are never
/// accepted silently.
/// </para>
/// </summary>
public static class CanonicalJson
{
    public static string Canonicalize(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64,
        });
        var builder = new StringBuilder();
        Write(document.RootElement, builder);
        return builder.ToString();
    }

    public static string Sha256Hex(string json) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonicalize(json))));

    private static void Write(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var members = element.EnumerateObject().ToList();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in members)
                {
                    if (!names.Add(member.Name))
                    {
                        throw new JsonException("duplicate member name");
                    }
                }

                builder.Append('{');
                var first = true;
                foreach (var member in members.OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(JsonSerializer.Serialize(member.Name)).Append(':');
                    Write(member.Value, builder);
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem)
                    {
                        builder.Append(',');
                    }

                    firstItem = false;
                    Write(item, builder);
                }

                builder.Append(']');
                break;
            case JsonValueKind.String:
                builder.Append(JsonSerializer.Serialize(element.GetString()));
                break;
            case JsonValueKind.Number:
                builder.Append(element.GetRawText());
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            case JsonValueKind.Null:
                builder.Append("null");
                break;
            default:
                throw new JsonException("unsupported JSON value");
        }
    }
}
