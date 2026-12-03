namespace DocRelay.Identity.Application.Accounts;

/// <summary>
/// What the control-plane role may read of a global account (exactly its granted columns; never the password hash).
/// A read model, not an Identity user: it carries no unread or defaulted fields.
/// </summary>
public sealed record AccountSnapshot(Guid Id, string Email, bool IsConfirmed, string Locale, string? ConcurrencyStamp)
{
    public bool IsPending => !IsConfirmed;

    public override string ToString() => $"{nameof(AccountSnapshot)} {{ redacted }}";
}
