namespace DocRelay.Identity.Application.Accounts;

/// <summary>A new pending account: server-generated id, the email, the resolved locale and the default time zone.</summary>
public sealed record NewPendingAccount(Guid Id, string Email, string Locale, string TimeZone)
{
    public override string ToString() => $"{nameof(NewPendingAccount)} {{ redacted }}";
}
