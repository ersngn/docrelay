namespace DocRelay.Identity.Application.Abuse;

/// <summary>The anonymous Identity operations with a shared per-client quota (ADR-015 Amendment A6).</summary>
public enum RequestQuotaOperation
{
    Register,
    VerifyEmail,
    ResendVerification,
}
