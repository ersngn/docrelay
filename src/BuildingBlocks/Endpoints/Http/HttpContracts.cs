using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocRelay.BuildingBlocks.Application.Concurrency;
using DocRelay.BuildingBlocks.Application.Idempotency;
using DocRelay.BuildingBlocks.Application.Pagination;
using DocRelay.BuildingBlocks.Application.Results;
using DocRelay.BuildingBlocks.Endpoints.Problems;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DocRelay.BuildingBlocks.Endpoints.Http;

/// <summary>Wire JSON rules (API Specification §2): camelCase, snake_case enums, unknown members rejected.</summary>
public static class ApiJson
{
    public static void Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.NumberHandling = JsonNumberHandling.Strict;
        options.Converters.Add(new SnakeCaseEnumConverterFactory());
    }

    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
/// Enums travel only as their exact snake_case wire value (Database Design enum dictionary); CLR names,
/// other casings and integers are rejected.
/// </summary>
public sealed class SnakeCaseEnumConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(SnakeCaseEnumConverter<>).MakeGenericType(typeToConvert))!;

    private sealed class SnakeCaseEnumConverter<TEnum> : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly Dictionary<TEnum, string> Names =
            Enum.GetValues<TEnum>().ToDictionary(static v => v, static v => JsonNamingPolicy.SnakeCaseLower.ConvertName(v.ToString()));

        private static readonly Dictionary<string, TEnum> Values = Names.ToDictionary(static p => p.Value, static p => p.Key, StringComparer.Ordinal);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { } name && Values.TryGetValue(name, out var value)
                ? value
                : throw new JsonException($"Expected a {typeof(TEnum).Name} wire value.");

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
        {
            ArgumentNullException.ThrowIfNull(writer);
            writer.WriteStringValue(Names.TryGetValue(value, out var name) ? name : throw new JsonException($"Undefined {typeof(TEnum).Name} value."));
        }
    }
}

/// <summary>
/// Serializes <see cref="long"/> as a decimal string (<c>version</c> and other int64 fields, API Specification
/// §2) so JavaScript clients never lose precision. Reads only the string form.
/// </summary>
public sealed class Int64AsStringConverter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String
            && Utf8Parser.TryParse(reader.ValueSpan, out long value, out var consumed)
            && consumed == reader.ValueSpan.Length
            && !reader.ValueIsEscaped)
        {
            return value;
        }

        throw new JsonException("Expected an int64 as a decimal string.");
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary><c>If-Match</c> handling (API guide §3): 428 when missing or <c>*</c>; comparison happens in the handler.</summary>
public static class Preconditions
{
    public static Precondition? Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers.IfMatch;
        if (values.Count == 0)
        {
            return null;
        }

        var raw = string.Join(", ", values.ToArray()).Trim();
        // "*" anywhere in the list is a wildcard, which versioned operations reject as 428.
        var isWildcard = raw.Split(',').Any(static part => part.Trim() == "*");
        return raw.Length == 0 || isWildcard ? null : new Precondition(raw);
    }

    /// <summary>The bound precondition for the current request; only valid behind <see cref="RequireIfMatch{TBuilder}"/>.</summary>
    public static Precondition Get(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Read(context.Request) ?? throw new InvalidOperationException("RequireIfMatch() is missing on this endpoint.");
    }

    public static TBuilder RequireIfMatch<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddEndpointFilter(static async (context, next) =>
            Read(context.HttpContext.Request) is null
                ? ApiProblem.Result(ErrorCodes.PreconditionRequired)
                : await next(context).ConfigureAwait(false));
        return builder;
    }

    /// <summary>Sets the strong ETag of the returned representation.</summary>
    public static void SetEntityTag(HttpResponse response, string entityTag)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityTag);
        response.Headers.ETag = entityTag;
    }
}

/// <summary><c>Idempotency-Key</c> handling: required and well-formed on marked writes (400 otherwise).</summary>
public static class IdempotencyKeys
{
    public const string HeaderName = "Idempotency-Key";

    public static TBuilder RequireIdempotencyKey<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddEndpointFilter(static async (context, next) =>
        {
            var values = context.HttpContext.Request.Headers[HeaderName];
            return values.Count == 1 && IdempotencyRequest.IsValidKey(values[0])
                ? await next(context).ConfigureAwait(false)
                : ApiProblem.Result(Error.Validation([new FieldError(HeaderName, FieldErrorCodes.InvalidFormat)]));
        });
        return builder;
    }

    /// <summary>
    /// Builds the request identity for an idempotent command: the key plus a fingerprint over the operation,
    /// the route resource, the canonical JSON of the bound payload and the original <c>If-Match</c>.
    /// </summary>
    public static IdempotencyRequest Create<TPayload>(HttpContext context, string operation, string resource, TPayload payload)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = context.Request.Headers[HeaderName].ToString();
        var canonical = JsonSerializer.SerializeToUtf8Bytes(payload, ApiJson.Options);
        var ifMatch = Preconditions.Read(context.Request)?.IfMatch;
        return new IdempotencyRequest(operation, key, IdempotencyFingerprint.Compute(operation, resource, canonical, ifMatch));
    }
}

/// <summary>Page parameters: <c>limit</c> 1–100 (default 25) and an opaque <c>cursor</c> of at most 2048 characters.</summary>
public static class PageQuery
{
    public static Result<PageRequest> Parse(string? limit, string? cursor)
    {
        var errors = new List<FieldError>();
        var size = PageRequest.DefaultLimit;
        if (limit is not null
            && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size is < 1 or > PageRequest.MaxLimit))
        {
            errors.Add(new FieldError("limit", FieldErrorCodes.OutOfRange));
        }

        if (cursor is not null && cursor.Length is 0 or > PageRequest.MaxCursorLength)
        {
            return Error.InvalidCursor;
        }

        return errors.Count > 0 ? Error.Validation(errors) : new PageRequest(size, cursor);
    }
}

/// <summary>Maps internal <see cref="Result{T}"/> to HTTP (API guide §8).</summary>
public static class ResultHttpExtensions
{
    public static IResult ToHttpResult<T>(this Result<T> result, Func<T, IResult> onSuccess)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        return result.IsSuccess ? onSuccess(result.Value) : ApiProblem.Result(result.Error);
    }
}
