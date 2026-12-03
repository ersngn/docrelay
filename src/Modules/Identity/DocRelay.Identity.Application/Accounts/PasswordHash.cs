namespace DocRelay.Identity.Application.Accounts;

/// <summary>A framework password hash (never the password). Never printed.</summary>
public sealed record PasswordHash(string Value)
{
    public override string ToString() => $"{nameof(PasswordHash)} {{ redacted }}";
}
