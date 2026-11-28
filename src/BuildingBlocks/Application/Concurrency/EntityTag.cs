using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DocRelay.BuildingBlocks.Application.Security;

namespace DocRelay.BuildingBlocks.Application.Concurrency;

/// <summary>
/// Opaque strong ETag bound to resource type, id, audience, representation variant and persisted version
/// (API guide §3). A different representation never shares a tag.
/// </summary>
public static class EntityTag
{
    private const string Prefix = "v1.";

    public static string For(string resourceType, Guid resourceId, ActorAudience audience, string variant, long version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceType);
        ArgumentNullException.ThrowIfNull(variant);
        ArgumentOutOfRangeException.ThrowIfNegative(version);

        var material = string.Join('\n',
            resourceType, resourceId.ToString("D"), audience.ToString(), variant, version.ToString(CultureInfo.InvariantCulture));
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return $"\"{Prefix}{Base64Url(digest.AsSpan(0, 18))}\"";
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// The client's <c>If-Match</c> value. The HTTP edge guarantees it is present and not <c>*</c> (428 otherwise).
/// Handlers compare it with the current tag <b>inside</b> their transaction and return 412 on mismatch.
/// Weak tags, lists and malformed values never match (strong comparison, RFC 9110 §13.1.1).
/// </summary>
public sealed record Precondition
{
    public Precondition(string ifMatch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ifMatch);
        IfMatch = ifMatch.Trim();
    }

    public string IfMatch { get; }

    public bool Matches(string currentEntityTag)
    {
        ArgumentNullException.ThrowIfNull(currentEntityTag);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(IfMatch), Encoding.UTF8.GetBytes(currentEntityTag));
    }
}
