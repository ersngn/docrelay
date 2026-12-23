using System.Globalization;
using System.Net.Mail;

namespace DocRelay.Automation.Domain.Invitations;

/// <summary>The fixed rules of invitation emails (N01 design §4.2, §4.4, §4.5; owner decision OD-N01-8).</summary>
public static class InvitationRules
{
    /// <summary>The only kind N01 writes (<c>notification_kind</c>).</summary>
    public const string Kind = "invitation";

    /// <summary>The longest business name the product stores, in Unicode code points.</summary>
    public const int BusinessNameMaxCodePoints = 160;

    private const int AddressMinLength = 3;
    private const int AddressMaxLength = 254;

    private static readonly HashSet<string> Locales = new(StringComparer.Ordinal) { "tr", "en" };

    /// <summary>The encrypted payload lives at most this long, and never longer than the link itself.</summary>
    public static TimeSpan PayloadLifetime { get; } = TimeSpan.FromHours(72);

    /// <summary>A payload with less time left than this is not sent.</summary>
    public static TimeSpan MinimumRemainingValidity { get; } = TimeSpan.FromMinutes(5);

    /// <summary>The least delay before the next attempt when the payload's key is missing, so that a wrong key ring can be corrected.</summary>
    public static TimeSpan KeyUnavailableRetryDelay { get; } = TimeSpan.FromHours(2);

    public static bool IsLocale(string? value) => value is not null && Locales.Contains(value);

    /// <summary>
    /// One plain address that the email sender accepts: printable ASCII (punycode domains), no display name, and a DNS domain with a dot,
    /// never a domain literal or a single label (the sender's own rule, <c>SmtpEmailSender</c>; a test compares the two).
    /// </summary>
    public static bool IsSendableAddress(string? value)
    {
        if (value is not { Length: >= AddressMinLength and <= AddressMaxLength } || value.Any(static c => c is < (char)0x21 or > (char)0x7E))
        {
            return false;
        }

        var at = value.IndexOf('@', StringComparison.Ordinal);
        if (at < 1 || at != value.LastIndexOf('@') || value[at - 1] == '.')
        {
            return false;
        }

        var domain = value[(at + 1)..];
        return domain.Contains('.', StringComparison.Ordinal) && !domain.StartsWith('[') && !domain.EndsWith('.')
            && Uri.CheckHostName(domain) == UriHostNameType.Dns
            && MailAddress.TryCreate(value, out var parsed) && parsed.Address == value && parsed.DisplayName.Length == 0;
    }

    /// <summary>One invitation per collection and link epoch (FR-054): every new link has a new epoch.</summary>
    public static string BusinessKey(Guid collectionId, int linkEpoch) => string.Create(CultureInfo.InvariantCulture, $"{Kind}:{collectionId:N}:{linkEpoch}");

    /// <summary>The end of the payload, to the microsecond that PostgreSQL stores.</summary>
    public static DateTimeOffset PayloadExpiresAt(DateTimeOffset now, DateTimeOffset linkExpiresAt)
    {
        var latest = now + PayloadLifetime;
        var end = (linkExpiresAt < latest ? linkExpiresAt : latest).ToUniversalTime();
        return end.AddTicks(-(end.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    /// <summary>Whether enough of the payload's lifetime is left to send it.</summary>
    public static bool MaySend(DateTimeOffset now, DateTimeOffset payloadExpiresAt) => payloadExpiresAt - now >= MinimumRemainingValidity;
}
