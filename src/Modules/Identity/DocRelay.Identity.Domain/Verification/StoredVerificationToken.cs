namespace DocRelay.Identity.Domain.Verification;

/// <summary>What the account's token row holds: nothing, a readable state, or a value that cannot be read.</summary>
public enum StoredTokenStatus
{
    Missing,
    Readable,
    Unreadable,
}

/// <summary>
/// The account's stored verification token, as read under its row lock. <see cref="StoredTokenStatus.Unreadable"/> is
/// kept distinct from <see cref="StoredTokenStatus.Missing"/>: an unreadable value is never treated as "no token, no
/// history" (fail closed).
/// </summary>
public sealed record StoredVerificationToken
{
    private StoredVerificationToken(StoredTokenStatus status, VerificationTokenState? state)
    {
        Status = status;
        State = state;
    }

    public static StoredVerificationToken Missing { get; } = new(StoredTokenStatus.Missing, null);

    public static StoredVerificationToken Unreadable { get; } = new(StoredTokenStatus.Unreadable, null);

    public StoredTokenStatus Status { get; }

    /// <summary>The state when <see cref="Status"/> is <see cref="StoredTokenStatus.Readable"/>; otherwise null.</summary>
    public VerificationTokenState? State { get; }

    public static StoredVerificationToken Of(VerificationTokenState state) =>
        new(StoredTokenStatus.Readable, state ?? throw new ArgumentNullException(nameof(state)));

    public override string ToString() => $"{nameof(StoredVerificationToken)} {{ {Status} }}";
}
