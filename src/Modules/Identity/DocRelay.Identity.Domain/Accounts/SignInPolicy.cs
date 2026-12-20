namespace DocRelay.Identity.Domain.Accounts;

/// <summary>What a sign-in attempt leads to (I04 design §5.6).</summary>
public enum SignInDecision
{
    /// <summary>Unknown, pending or wrong password: the one public refusal.</summary>
    Refuse = 1,

    /// <summary>A business session.</summary>
    Session = 2,

    /// <summary>A second-factor challenge; no session yet.</summary>
    SecondFactor = 3,
}

/// <summary>
/// Which account may sign in (I02, ADR-015 A1.5, A8; I04, A11): an existing, confirmed account whose password verified.
/// A pending account has no password (A2.1). An account with MFA active — decided fail-closed from the flag or an active
/// authenticator — gets a second-factor challenge instead of a session. Every refusal is the same public outcome.
/// </summary>
public static class SignInPolicy
{
    public static SignInDecision Decide(bool accountExists, bool emailConfirmed, bool passwordVerified, bool mfaActive) =>
        !(accountExists && emailConfirmed && passwordVerified) ? SignInDecision.Refuse
        : mfaActive ? SignInDecision.SecondFactor
        : SignInDecision.Session;
}
