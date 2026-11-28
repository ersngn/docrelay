using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocRelay.BuildingBlocks.Application.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace DocRelay.BuildingBlocks.Endpoints.Problems;

/// <summary>
/// Language selection (API Specification §2): an explicit <c>Accept-Language</c> of <c>tr</c> or <c>en</c>
/// (highest quality wins, region subtags allowed), otherwise <c>en</c>. Actor/workspace locale fallback
/// arrives with the identity/workspace stories.
/// </summary>
public static class ApiLanguage
{
    public static CultureInfo English { get; } = CultureInfo.GetCultureInfo("en");

    public static CultureInfo Turkish { get; } = CultureInfo.GetCultureInfo("tr");

    public static CultureInfo Resolve(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        IList<StringWithQualityHeaderValue> values;
        try
        {
            values = request.GetTypedHeaders().AcceptLanguage;
        }
        catch (FormatException)
        {
            return English;
        }

        CultureInfo? best = null;
        var bestQuality = 0.0;
        foreach (var value in values)
        {
            var quality = value.Quality ?? 1.0;
            var tag = value.Value.Value ?? "";
            var culture = Primary(tag, "tr") ? Turkish : Primary(tag, "en") ? English : null;
            if (culture is not null && quality > bestQuality)
            {
                best = culture;
                bestQuality = quality;
            }
        }

        return best ?? English;
    }

    private static bool Primary(string tag, string language) =>
        tag.Equals(language, StringComparison.OrdinalIgnoreCase)
        || (tag.Length > language.Length && tag[language.Length] == '-' && tag.StartsWith(language, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Writes RFC 9457 Problem Details in exactly the OpenAPI <c>Problem</c> shape (ADR-014 §3): no extension
/// members, no exception data, localized title and field messages, <c>application/problem+json</c>.
/// </summary>
public static class ApiProblem
{
    public const string ContentType = "application/problem+json";
    public const string TypePrefix = "urn:docrelay:problem:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>An endpoint result for an application <see cref="Error"/>.</summary>
    public static IResult Result(Error error) => new ProblemResult(error, null);

    public static IResult Result(string code) => new ProblemResult(new Error(code), null);

    public static Task WriteAsync(HttpContext context, Error error, int? statusOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(error);

        var culture = ApiLanguage.Resolve(context.Request);
        var status = statusOverride ?? ProblemCatalog.StatusOf(error.Code);
        var document = new ProblemDocument(
            Type: TypePrefix + error.Code.ToLowerInvariant().Replace('_', '-'),
            Title: ProblemTexts.Title(error.Code, culture),
            Status: status,
            Code: error.Code,
            TraceId: Activity.Current?.TraceId.ToHexString() ?? context.TraceIdentifier,
            Errors: error.FieldErrors.Count == 0
                ? null
                : error.FieldErrors.Select(f => new FieldErrorDocument(f.Field, f.Code, ProblemTexts.Field(f.Code, culture))).ToList());

        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = ContentType;
        response.Headers.ContentLanguage = culture.Name;
        response.Headers.CacheControl = "no-store";
        return JsonSerializer.SerializeAsync(response.Body, document, Json, context.RequestAborted);
    }

    private sealed record ProblemDocument(
        string Type, string Title, int Status, string Code, string TraceId, IReadOnlyList<FieldErrorDocument>? Errors);

    private sealed record FieldErrorDocument(string Field, string Code, string Message);

    private sealed class ProblemResult(Error error, int? status) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => status ?? ProblemCatalog.StatusOf(error.Code);

        public Task ExecuteAsync(HttpContext httpContext) => WriteAsync(httpContext, error, status);
    }
}
