namespace DocRelay.BuildingBlocks.Application.Results;

/// <summary>
/// Stable public error codes from <c>docs/api/error_catalog.json</c>. Codes are locale-independent;
/// messages and HTTP statuses are resolved at the HTTP edge. A drift test keeps this list equal to the catalog.
/// </summary>
public static class ErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string InvalidCursor = "INVALID_CURSOR";
    public const string AuthRequired = "AUTH_REQUIRED";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string LinkInvalid = "LINK_INVALID";
    public const string OtpInvalid = "OTP_INVALID";
    public const string WebhookSignatureInvalid = "WEBHOOK_SIGNATURE_INVALID";
    public const string Forbidden = "FORBIDDEN";
    public const string CsrfInvalid = "CSRF_INVALID";
    public const string StepUpRequired = "STEP_UP_REQUIRED";
    public const string NotFound = "NOT_FOUND";
    public const string StateConflict = "STATE_CONFLICT";
    public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string OperationInProgress = "OPERATION_IN_PROGRESS";
    public const string QuotaExceeded = "QUOTA_EXCEEDED";
    public const string PlanRestricted = "PLAN_RESTRICTED";
    public const string ReviewStale = "REVIEW_STALE";
    public const string UploadExpired = "UPLOAD_EXPIRED";
    public const string FileNotClean = "FILE_NOT_CLEAN";
    public const string NoEligibleRequirements = "NO_ELIGIBLE_REQUIREMENTS";
    public const string LegalHoldActive = "LEGAL_HOLD_ACTIVE";
    public const string DuplicateContact = "DUPLICATE_CONTACT";
    public const string VersionMismatch = "VERSION_MISMATCH";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string UnsupportedMediaType = "UNSUPPORTED_MEDIA_TYPE";
    public const string DomainValidationFailed = "DOMAIN_VALIDATION_FAILED";
    public const string RejectionReasonRequired = "REJECTION_REASON_REQUIRED";
    public const string FileChecksumMismatch = "FILE_CHECKSUM_MISMATCH";
    public const string RequirementsIncomplete = "REQUIREMENTS_INCOMPLETE";
    public const string PreconditionRequired = "PRECONDITION_REQUIRED";
    public const string RateLimited = "RATE_LIMITED";
    public const string InternalError = "INTERNAL_ERROR";
    public const string ServiceUnavailable = "SERVICE_UNAVAILABLE";

    public static IReadOnlyList<string> All { get; } =
    [
        ValidationFailed, InvalidCursor, AuthRequired, InvalidCredentials, LinkInvalid, OtpInvalid,
        WebhookSignatureInvalid, Forbidden, CsrfInvalid, StepUpRequired, NotFound, StateConflict,
        IdempotencyConflict, OperationInProgress, QuotaExceeded, PlanRestricted, ReviewStale, UploadExpired,
        FileNotClean, NoEligibleRequirements, LegalHoldActive, DuplicateContact, VersionMismatch,
        PayloadTooLarge, UnsupportedMediaType, DomainValidationFailed, RejectionReasonRequired,
        FileChecksumMismatch, RequirementsIncomplete, PreconditionRequired, RateLimited, InternalError,
        ServiceUnavailable,
    ];
}

/// <summary>Stable field-level error codes; localized at the HTTP edge (never validator message text).</summary>
public static class FieldErrorCodes
{
    public const string Required = "REQUIRED";
    public const string TooLong = "TOO_LONG";
    public const string TooShort = "TOO_SHORT";
    public const string OutOfRange = "OUT_OF_RANGE";
    public const string InvalidFormat = "INVALID_FORMAT";
    public const string Invalid = "INVALID";

    public static IReadOnlyList<string> All { get; } = [Required, TooLong, TooShort, OutOfRange, InvalidFormat, Invalid];
}
