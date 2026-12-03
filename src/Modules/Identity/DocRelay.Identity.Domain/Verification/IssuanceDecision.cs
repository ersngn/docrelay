namespace DocRelay.Identity.Domain.Verification;

/// <summary>The outcome of <see cref="VerificationIssuancePolicy.Decide"/>. Only <see cref="Issue"/> issues a token.</summary>
public enum IssuanceDecision
{
    Issue,

    /// <summary>The account is unknown or already confirmed.</summary>
    AccountNotPending,

    /// <summary>The stored token state cannot be read: no issuance (fail closed).</summary>
    StateUnreadable,

    /// <summary>The stored token was already consumed.</summary>
    TokenConsumed,

    /// <summary>Registration while the current token is still valid: keep it.</summary>
    KeepValidToken,

    /// <summary>Less than the cooldown since the last issuance.</summary>
    CoolingDown,

    /// <summary>The rolling window already holds the configured number of issuances.</summary>
    IssuanceCapReached,

    /// <summary>
    /// The token store's re-check under the locks refused the new state (for example the database clock stepped back
    /// between the two readings). Nothing is written; the caller answers like any other denial.
    /// </summary>
    RefusedOnRecheck,
}
