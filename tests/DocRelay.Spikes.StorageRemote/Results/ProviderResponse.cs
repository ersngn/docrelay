namespace DocRelay.Spikes.StorageRemote.Results;

/// <summary>What happened to one attempted provider request, reduced to safe semantic facts. Raw bodies,
/// messages, URLs and exceptions are never retained.</summary>
public enum ResponseKind
{
    /// <summary>The request was not sent (budget, stop, gate or missing adapter).</summary>
    NotAttempted,
    Success,
    ProviderError,
    Transport,
    Dns,
    Tls,
    Timeout,
    Throttled,
    CredentialFailure,

    /// <summary>The adapter could not interpret the provider's answer (for example malformed JSON). Never evidence.</summary>
    UnexpectedResponse,

    /// <summary>The request was cancelled by a stop after dispatch began: it may or may not have reached the
    /// provider. Never evidence; its reservation stays charged.</summary>
    Cancelled,
}

/// <summary>Denial context derived from documented AccessDenied phrasings (for example "with an explicit deny in
/// a service control policy"). The phrasings are an EXPECTATION to be confirmed in Phase 1; anything else is
/// <see cref="Unknown"/>. The raw message is parsed in memory and discarded.</summary>
public enum DenyDetail
{
    None,
    Unknown,
    ExplicitDenyIdentityPolicy,
    ExplicitDenyResourcePolicy,
    ExplicitDenyServiceControlPolicy,
    ExplicitDenyResourceControlPolicy,
    ExplicitDenySessionPolicy,
    ExplicitDenyPermissionsBoundary,
    NoIdentityPolicyAllows,
    RequestExpired,
    KmsDenied,
}

public sealed record ProviderResponse(ResponseKind Kind, int? HttpStatus, string? ErrorCode, DenyDetail Detail)
{
    public static ProviderResponse NotAttempted { get; } = new(ResponseKind.NotAttempted, null, null, DenyDetail.None);

    public static ProviderResponse Ok(int status = 200) => new(ResponseKind.Success, status, null, DenyDetail.None);

    public static ProviderResponse Error(int status, string code, DenyDetail detail = DenyDetail.None) =>
        new(ResponseKind.ProviderError, status, ErrorCodes.Normalize(code), detail);

    public static ProviderResponse Infrastructure(ResponseKind kind) => new(kind, null, null, DenyDetail.None);
}

/// <summary>Allowlist of provider error codes that may appear in evidence. Anything else becomes
/// <c>Unrecognized</c>, so arbitrary provider text can never reach evidence through this field.</summary>
public static class ErrorCodes
{
    public const string AccessDenied = "AccessDenied";
    public const string SignatureDoesNotMatch = "SignatureDoesNotMatch";
    public const string BadDigest = "BadDigest";
    public const string NoSuchVersion = "NoSuchVersion";
    public const string NoSuchKey = "NoSuchKey";
    public const string InvalidArgument = "InvalidArgument";
    public const string PreconditionFailed = "PreconditionFailed";
    public const string ConditionalRequestConflict = "ConditionalRequestConflict";
    public const string MethodNotAllowed = "MethodNotAllowed";
    public const string MissingContentLength = "MissingContentLength";
    public const string NotImplemented = "NotImplemented";
    public const string InvalidRequest = "InvalidRequest";
    public const string XAmzContentSha256Mismatch = "XAmzContentSHA256Mismatch";
    public const string IncompleteBody = "IncompleteBody";
    public const string EntityTooSmall = "EntityTooSmall";
    public const string KmsAccessDenied = "KMS.AccessDeniedException";
    public const string ExpiredToken = "ExpiredToken";
    public const string InvalidToken = "InvalidToken";
    public const string InvalidAccessKeyId = "InvalidAccessKeyId";
    public const string SlowDown = "SlowDown";
    public const string Throttling = "Throttling";
    public const string RequestTimeout = "RequestTimeout";
    public const string MalformedPolicy = "MalformedPolicy";
    public const string Forbidden = "Forbidden";
    public const string NotFound = "NotFound";

    // Control-plane codes (STS, IAM, KMS, tagging, Access Analyzer, S3 Control).
    public const string AccessDeniedException = "AccessDeniedException";
    public const string NoSuchEntity = "NoSuchEntity";
    public const string NotFoundException = "NotFoundException";
    public const string ResourceNotFoundException = "ResourceNotFoundException";
    public const string NoSuchPublicAccessBlockConfiguration = "NoSuchPublicAccessBlockConfiguration";
    public const string ValidationException = "ValidationException";
    public const string ExpiredTokenException = "ExpiredTokenException";
    public const string InvalidClientTokenId = "InvalidClientTokenId";
    public const string UnrecognizedClientException = "UnrecognizedClientException";
    public const string ThrottlingException = "ThrottlingException";
    public const string AccessControlListNotSupported = "AccessControlListNotSupported";

    /// <summary>The browser refused the request itself (CORS preflight or response check); no HTTP status.</summary>
    public const string BrowserBlocked = "BrowserBlocked";

    /// <summary>HEAD responses (and some others) carry no error body, so there is no provider code.</summary>
    public const string NoErrorBody = "NoErrorBody";
    public const string Unrecognized = "Unrecognized";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        AccessDenied, SignatureDoesNotMatch, BadDigest, NoSuchVersion, NoSuchKey, InvalidArgument, PreconditionFailed,
        ConditionalRequestConflict, MethodNotAllowed, MissingContentLength, NotImplemented, InvalidRequest,
        XAmzContentSha256Mismatch, IncompleteBody, EntityTooSmall, KmsAccessDenied, ExpiredToken, InvalidToken,
        InvalidAccessKeyId, SlowDown, Throttling, RequestTimeout, MalformedPolicy, Forbidden, NotFound, NoErrorBody,
        AccessDeniedException, NoSuchEntity, NotFoundException, ResourceNotFoundException, NoSuchPublicAccessBlockConfiguration,
        ValidationException, ExpiredTokenException, InvalidClientTokenId, UnrecognizedClientException, ThrottlingException,
        AccessControlListNotSupported, BrowserBlocked,
    };

    public static string Normalize(string? code) =>
        string.IsNullOrEmpty(code) ? NoErrorBody : Known.Contains(code) ? code : Unrecognized;

    public static bool IsThrottling(string? code) => code is SlowDown or Throttling or ThrottlingException;

    public static bool IsCredentialFailure(string? code) =>
        code is ExpiredToken or InvalidToken or InvalidAccessKeyId or ExpiredTokenException or InvalidClientTokenId or UnrecognizedClientException;
}
