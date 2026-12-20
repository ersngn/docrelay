namespace DocRelay.Identity.Domain.Mfa;

/// <summary>The two independently budgeted second factors (I04 design §5.8).</summary>
public enum SecondFactorKind
{
    Totp = 1,
    Recovery = 2,
}

/// <summary>An account's failure budget for one factor kind: the window start, its failures and a running cooldown.</summary>
public sealed record SecondFactorBudgetState(DateTimeOffset WindowStartedAt, int Failures, DateTimeOffset? CooldownUntil);

/// <summary>
/// The per-account second-factor failure budgets (I04 design §5.8, owner-approved OD-I04-5): a 24-hour window that starts
/// at the first failure; TOTP at most 10 failures, recovery codes at most 20; a progressive cooldown before the next
/// check. Nothing but the end of the window resets a budget — a success, a new challenge, a new session, re-enrolment or
/// a password change leave it unchanged (the callers never write it on success). Pure policy; the caller reads and
/// writes the state under the account lock in one always-committed transaction.
/// </summary>
public static class SecondFactorBudget
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public static int Limit(SecondFactorKind kind) => kind == SecondFactorKind.Totp ? 10 : 20;

    /// <summary>The cooldown that follows the <paramref name="failures"/>-th failure of a window (null = none).</summary>
    public static TimeSpan? CooldownAfter(SecondFactorKind kind, int failures) => kind switch
    {
        SecondFactorKind.Totp => failures switch
        {
            <= 2 => null,
            3 => TimeSpan.FromMinutes(1),
            4 => TimeSpan.FromMinutes(5),
            5 => TimeSpan.FromMinutes(15),
            6 => TimeSpan.FromMinutes(30),
            7 => TimeSpan.FromHours(1),
            8 => TimeSpan.FromHours(2),
            9 => TimeSpan.FromHours(4),
            _ => null, // the 10th ends the window's budget
        },
        SecondFactorKind.Recovery => failures switch
        {
            <= 4 => null,
            <= 9 => TimeSpan.FromMinutes(1),
            <= 14 => TimeSpan.FromMinutes(15),
            <= 19 => TimeSpan.FromHours(1),
            _ => null, // the 20th ends the window's budget
        },
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>How long the caller must wait before a check of this kind may run, or null when it may run now.</summary>
    public static TimeSpan? RetryAfter(SecondFactorKind kind, SecondFactorBudgetState? state, DateTimeOffset now)
    {
        if (state is null || now >= state.WindowStartedAt + Window)
        {
            return null;
        }

        if (state.Failures >= Limit(kind))
        {
            return Positive(state.WindowStartedAt + Window - now);
        }

        return state.CooldownUntil is { } until && until > now ? Positive(until - now) : null;
    }

    /// <summary>The state after one more failure at <paramref name="now"/> (a new window when the old one has ended).</summary>
    public static SecondFactorBudgetState AfterFailure(SecondFactorKind kind, SecondFactorBudgetState? state, DateTimeOffset now)
    {
        var (start, failures) = state is null || now >= state.WindowStartedAt + Window
            ? (now, 1)
            : (state.WindowStartedAt, state.Failures + 1);
        var cooldown = CooldownAfter(kind, failures);
        return new SecondFactorBudgetState(start, failures, cooldown is { } c ? now + c : null);
    }

    private static TimeSpan Positive(TimeSpan value) => value < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : value;
}
