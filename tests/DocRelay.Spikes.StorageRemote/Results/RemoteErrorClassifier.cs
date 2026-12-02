using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace DocRelay.Spikes.StorageRemote.Results;

/// <summary>
/// Turns raw provider outcomes into <see cref="ProviderResponse"/>. Raw text is examined in memory only and never
/// stored. Throttling, credential, DNS, TLS, timeout and transport failures are separated from provider denials so
/// they can never count as security evidence (H-06).
/// </summary>
public static class RemoteErrorClassifier
{
    public static ProviderResponse FromProviderError(int httpStatus, string? errorCode, string? rawMessage)
    {
        var code = ErrorCodes.Normalize(errorCode);
        if (ErrorCodes.IsThrottling(code) || httpStatus == 503 && code == ErrorCodes.Unrecognized)
        {
            return ProviderResponse.Infrastructure(ResponseKind.Throttled);
        }

        if (ErrorCodes.IsCredentialFailure(code))
        {
            return new ProviderResponse(ResponseKind.CredentialFailure, httpStatus, code, DenyDetail.None);
        }

        if (code == ErrorCodes.RequestTimeout)
        {
            return ProviderResponse.Infrastructure(ResponseKind.Timeout);
        }

        var detail = code is ErrorCodes.AccessDenied or ErrorCodes.KmsAccessDenied or ErrorCodes.AccessDeniedException ? ParseDenyDetail(code, rawMessage) : DenyDetail.None;
        return new ProviderResponse(ResponseKind.ProviderError, httpStatus, code, detail);
    }

    /// <summary>Maps documented AccessDenied phrasings to <see cref="DenyDetail"/> (expectation; verified in
    /// Phase 1). The message is not retained.</summary>
    public static DenyDetail ParseDenyDetail(string code, string? rawMessage)
    {
        if (code == ErrorCodes.KmsAccessDenied)
        {
            return DenyDetail.KmsDenied;
        }

        if (string.IsNullOrEmpty(rawMessage))
        {
            return DenyDetail.Unknown;
        }

        var m = rawMessage;
        if (Contains(m, "Request has expired"))
        {
            return DenyDetail.RequestExpired;
        }

        // A KMS denial surfaced by S3 names a kms: action ("not authorized to perform: kms:Decrypt ...") and must be
        // recognized before the generic identity-policy phrasings that also appear in such messages.
        if (Contains(m, "perform: kms:") || Contains(m, "KMS.AccessDenied") || Contains(m, "AWS KMS"))
        {
            return DenyDetail.KmsDenied;
        }

        if (Contains(m, "explicit deny in a service control policy"))
        {
            return DenyDetail.ExplicitDenyServiceControlPolicy;
        }

        if (Contains(m, "explicit deny in a resource control policy"))
        {
            return DenyDetail.ExplicitDenyResourceControlPolicy;
        }

        if (Contains(m, "explicit deny in an identity-based policy"))
        {
            return DenyDetail.ExplicitDenyIdentityPolicy;
        }

        if (Contains(m, "explicit deny in a resource-based policy"))
        {
            return DenyDetail.ExplicitDenyResourcePolicy;
        }

        if (Contains(m, "explicit deny in a session policy"))
        {
            return DenyDetail.ExplicitDenySessionPolicy;
        }

        if (Contains(m, "explicit deny in a permissions boundary"))
        {
            return DenyDetail.ExplicitDenyPermissionsBoundary;
        }

        if (Contains(m, "no identity-based policy allows"))
        {
            return DenyDetail.NoIdentityPolicyAllows;
        }

        return DenyDetail.Unknown;

        static bool Contains(string text, string phrase) => text.Contains(phrase, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Classifies a transport-level exception without keeping its message.</summary>
    public static ProviderResponse FromException(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case OperationCanceledException or TimeoutException:
                    return ProviderResponse.Infrastructure(ResponseKind.Timeout);
                case AuthenticationException:
                    return ProviderResponse.Infrastructure(ResponseKind.Tls);
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return ProviderResponse.Infrastructure(ResponseKind.Dns);
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }:
                    return ProviderResponse.Infrastructure(ResponseKind.Dns);
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }:
                    return ProviderResponse.Infrastructure(ResponseKind.Tls);
                default:
                    break;
            }
        }

        return ProviderResponse.Infrastructure(ResponseKind.Transport);
    }

    public static bool IsInfrastructure(ProviderResponse r) =>
        r.Kind is ResponseKind.Transport or ResponseKind.Dns or ResponseKind.Tls or ResponseKind.Timeout
            or ResponseKind.Throttled or ResponseKind.CredentialFailure or ResponseKind.UnexpectedResponse
            or ResponseKind.Cancelled;

    public static int Status(HttpStatusCode code) => (int)code;
}
