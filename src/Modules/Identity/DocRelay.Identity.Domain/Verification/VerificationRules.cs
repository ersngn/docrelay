namespace DocRelay.Identity.Domain.Verification;

/// <summary>The committed request bounds of a verification token (VerifyEmailRequest.token).</summary>
public static class VerificationRules
{
    public const int TokenMinLength = 16;

    public const int TokenMaxLength = 512;
}
