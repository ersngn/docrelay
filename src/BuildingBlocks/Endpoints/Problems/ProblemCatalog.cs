using System.Globalization;
using System.Resources;
using DocRelay.BuildingBlocks.Application.Results;
using Microsoft.AspNetCore.Http;

namespace DocRelay.BuildingBlocks.Endpoints.Problems;

/// <summary>
/// HTTP status per stable code, mirrored from <c>docs/api/error_catalog.json</c> (drift-tested), and the
/// mapping used for framework-generated status codes.
/// </summary>
public static class ProblemCatalog
{
    public static IReadOnlyDictionary<string, int> Statuses { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [ErrorCodes.ValidationFailed] = 400,
        [ErrorCodes.InvalidCursor] = 400,
        [ErrorCodes.AuthRequired] = 401,
        [ErrorCodes.InvalidCredentials] = 401,
        [ErrorCodes.LinkInvalid] = 401,
        [ErrorCodes.OtpInvalid] = 401,
        [ErrorCodes.WebhookSignatureInvalid] = 401,
        [ErrorCodes.Forbidden] = 403,
        [ErrorCodes.CsrfInvalid] = 403,
        [ErrorCodes.StepUpRequired] = 403,
        [ErrorCodes.NotFound] = 404,
        [ErrorCodes.StateConflict] = 409,
        [ErrorCodes.IdempotencyConflict] = 409,
        [ErrorCodes.OperationInProgress] = 409,
        [ErrorCodes.QuotaExceeded] = 409,
        [ErrorCodes.PlanRestricted] = 409,
        [ErrorCodes.ReviewStale] = 409,
        [ErrorCodes.UploadExpired] = 409,
        [ErrorCodes.FileNotClean] = 409,
        [ErrorCodes.NoEligibleRequirements] = 409,
        [ErrorCodes.LegalHoldActive] = 409,
        [ErrorCodes.DuplicateContact] = 409,
        [ErrorCodes.VersionMismatch] = 412,
        [ErrorCodes.PayloadTooLarge] = 413,
        [ErrorCodes.UnsupportedMediaType] = 415,
        [ErrorCodes.DomainValidationFailed] = 422,
        [ErrorCodes.RejectionReasonRequired] = 422,
        [ErrorCodes.FileChecksumMismatch] = 422,
        [ErrorCodes.RequirementsIncomplete] = 422,
        [ErrorCodes.PreconditionRequired] = 428,
        [ErrorCodes.RateLimited] = 429,
        [ErrorCodes.InternalError] = 500,
        [ErrorCodes.ServiceUnavailable] = 503,
    };

    public static int StatusOf(string code) =>
        Statuses.TryGetValue(code, out var status)
            ? status
            : throw new InvalidOperationException($"Error code '{code}' is not in the public error catalog.");

    /// <summary>
    /// Code for a bare framework status (no handler-supplied code). 405 is reported as 404: the contract
    /// has no 405 and the method set of a route is not disclosed (ADR-014 §3).
    /// </summary>
    public static (int Status, string Code) ForFrameworkStatus(int status) => status switch
    {
        StatusCodes.Status400BadRequest => (400, ErrorCodes.ValidationFailed),
        StatusCodes.Status401Unauthorized => (401, ErrorCodes.AuthRequired),
        StatusCodes.Status403Forbidden => (403, ErrorCodes.Forbidden),
        StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed => (404, ErrorCodes.NotFound),
        StatusCodes.Status412PreconditionFailed => (412, ErrorCodes.VersionMismatch),
        StatusCodes.Status413PayloadTooLarge => (413, ErrorCodes.PayloadTooLarge),
        StatusCodes.Status415UnsupportedMediaType => (415, ErrorCodes.UnsupportedMediaType),
        StatusCodes.Status428PreconditionRequired => (428, ErrorCodes.PreconditionRequired),
        StatusCodes.Status429TooManyRequests => (429, ErrorCodes.RateLimited),
        StatusCodes.Status503ServiceUnavailable => (503, ErrorCodes.ServiceUnavailable),
        >= 400 and < 500 => (400, ErrorCodes.ValidationFailed),
        _ => (500, ErrorCodes.InternalError),
    };
}

/// <summary>Localized texts for codes and field codes (TR/EN resources generated from the catalog).</summary>
public static class ProblemTexts
{
    public static ResourceManager Resources { get; } =
        new("DocRelay.BuildingBlocks.Endpoints.Resources.ProblemMessages", typeof(ProblemTexts).Assembly);

    public static string Title(string code, CultureInfo culture) =>
        Resources.GetString(code, culture) ?? throw new InvalidOperationException($"No localized text for error code '{code}'.");

    public static string Field(string fieldCode, CultureInfo culture) =>
        Resources.GetString("FIELD_" + fieldCode, culture)
        ?? Resources.GetString("FIELD_" + FieldErrorCodes.Invalid, culture)!;
}
