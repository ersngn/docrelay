using System.Globalization;

namespace DocRelay.Identity.Infrastructure.Outbound;

/// <summary>
/// The row values a payload is bound to (CR-I01-03, payload contract v2): message id, kind, recipient, locale and expiry.
/// They become Data Protection sub-purposes, so a payload copied to another row, or a row whose values changed, does not
/// decrypt. The relay can verify them with the columns it already reads (no new grant).
/// </summary>
public sealed record OutboundBinding(Guid MessageId, string Kind, string RecipientEmail, string Locale, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{nameof(OutboundBinding)} {{ redacted }}";

    internal string[] Purposes() =>
    [
        MessageId.ToString("D"),
        Kind,
        RecipientEmail,
        Locale,
        ExpiresAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
    ];
}
