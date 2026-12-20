namespace DocRelay.Identity.Application.Abuse;

/// <summary>
/// The anonymous Identity operations with a shared quota (ADR-015 Amendment A6; sign-in partitions by I02, A8.3). The
/// sign-in account partitions are keyed by the normalized email (and the client address), never stored in clear.
/// </summary>
public enum RequestQuotaOperation
{
    Register,
    VerifyEmail,
    ResendVerification,

    /// <summary>Per client address.</summary>
    SignIn,

    /// <summary>Per account (normalized email), whatever the address: the ceiling.</summary>
    SignInAccount,

    /// <summary>Per account and client address: the tight limit.</summary>
    SignInAccountClient,

    /// <summary>I04: per client address, the anonymous second sign-in step (binding mismatches included).</summary>
    MfaVerify,

    /// <summary>I04: per business session, step-up requests (wrong passwords included).</summary>
    StepUpSession,

    /// <summary>I04: per business session, MFA setup confirmations (codes of the pending secret).</summary>
    MfaConfirmSession,
}
