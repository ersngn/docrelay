namespace DocRelay.Identity.Domain.Verification;

/// <summary>What asks for a verification token.</summary>
public enum ReissueTrigger
{
    /// <summary>Register (a new account, or an existing pending one): never replaces a still-valid token.</summary>
    Registration,

    /// <summary>Explicit ResendVerification: replaces the token, within the cooldown and the issuance cap.</summary>
    Resend,
}
