using System.Text.Json;
using System.Text.Json.Serialization;

namespace DocRelay.Spikes.StorageRemote.Configuration;

/// <summary>Strict JSON parsing for operator inputs: unknown members, missing required members, comments,
/// trailing commas and duplicate properties are all rejected.</summary>
public static class StrictJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>Parses or returns a sanitized error. JSON exception text can echo input fragments, so it is
    /// reduced to the failing JSON path only.</summary>
    public static (T? Value, string? Error) TryParse<T>(string json)
        where T : class
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, Options);
            return value is null ? (null, "document is null") : (value, null);
        }
        catch (JsonException ex)
        {
            return (null, $"invalid JSON at {ex.Path ?? "$"}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return (null, "invalid JSON document");
        }
    }
}
