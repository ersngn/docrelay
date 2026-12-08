namespace DocRelay.Identity.Domain.Accounts;

/// <summary>
/// Which account may receive a business session (I02, ADR-015 A1.5 and A8): an existing, confirmed account whose password
/// verified and which needs no second factor. A pending account has no password (A2.1), and before I04 an account with
/// MFA enabled cannot complete sign-in, so both fail like a wrong password. Every refusal is the same public outcome.
/// </summary>
public static class SignInPolicy
{
    public static bool MaySignIn(bool accountExists, bool emailConfirmed, bool passwordVerified, bool twoFactorEnabled) =>
        accountExists && emailConfirmed && passwordVerified && !twoFactorEnabled;
}
