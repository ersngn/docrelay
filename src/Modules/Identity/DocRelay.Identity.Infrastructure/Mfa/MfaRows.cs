namespace DocRelay.Identity.Infrastructure.Mfa;

/// <summary><c>identity.mfa_authenticators</c> (I04 design §5.2): one row per account; active while <c>disabled_at</c> is NULL.</summary>
internal sealed class MfaAuthenticatorRow
{
    public Guid UserId { get; set; }

    public byte[] ProtectedSecret { get; set; } = [];

    public long LastUsedStep { get; set; }

    public DateTimeOffset EnabledAt { get; set; }

    public DateTimeOffset? DisabledAt { get; set; }

    public override string ToString() => $"{nameof(MfaAuthenticatorRow)} {{ {UserId}, redacted }}";
}

/// <summary><c>identity.mfa_setups</c>: a pending enrolment of one session.</summary>
internal sealed class MfaSetupRow
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public Guid SessionId { get; set; }

    public byte[] ProtectedSecret { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }

    public DateTimeOffset? SupersededAt { get; set; }

    public override string ToString() => $"{nameof(MfaSetupRow)} {{ {Id}, redacted }}";
}

/// <summary><c>identity.mfa_recovery_codes</c>: one salted PBKDF2 hash per code.</summary>
internal sealed class MfaRecoveryCodeRow
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string CodeHash { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public override string ToString() => $"{nameof(MfaRecoveryCodeRow)} {{ {Id}, redacted }}";
}

/// <summary><c>identity.mfa_challenges</c>: the second sign-in step, bound to a browser secret and the account stamp.</summary>
internal sealed class MfaChallengeRow
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public byte[] BindingHash { get; set; } = [];

    public byte[] StampHash { get; set; } = [];

    public bool RememberMe { get; set; }

    public Guid? ReplacedSessionId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public int FailedAttempts { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }

    public override string ToString() => $"{nameof(MfaChallengeRow)} {{ {Id}, redacted }}";
}

/// <summary><c>identity.mfa_failure_budgets</c>: an account's failures of one factor kind in the current 24-hour window.</summary>
internal sealed class MfaFailureBudgetRow
{
    public const string Totp = "totp";
    public const string Recovery = "recovery";

    public Guid UserId { get; set; }

    public string Factor { get; set; } = "";

    public DateTimeOffset WindowStartedAt { get; set; }

    public int Failures { get; set; }

    public DateTimeOffset? CooldownUntil { get; set; }
}

/// <summary><c>identity.step_up_grants</c>: a five-minute, single-use, session- and action-bound recent-authentication grant.</summary>
internal sealed class StepUpGrantRow
{
    public Guid Id { get; set; }

    public Guid SessionId { get; set; }

    public Guid UserId { get; set; }

    public string Action { get; set; } = "";

    public Guid? ResourceId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }

    public DateTimeOffset? SupersededAt { get; set; }
}
