using System.Globalization;
using System.Net;
using System.Resources;
using System.Text;
using DocRelay.BuildingBlocks.Infrastructure.Email;

namespace DocRelay.Identity.Infrastructure.Outbound.Delivery;

/// <summary>
/// The verification email in Turkish or English (ADR-015 Amendment A7): a localized subject, the reason for the email,
/// the account-completion link as a button and as plain text, the remaining validity and what to do if the recipient did
/// not start this. The link is <c>{PortalOrigin}/{locale}/verify-email#token={token}</c> — the configured origin only
/// (never a request's Host), the row's locale, the token percent-encoded in the fragment (I01-T02 contract). Every
/// dynamic value is HTML-encoded; no tracking, images or marketing content.
/// </summary>
public sealed class VerificationEmailComposer(Uri portalOrigin)
{
    private static readonly ResourceManager Texts =
        new("DocRelay.Identity.Infrastructure.Resources.VerificationEmail", typeof(VerificationEmailComposer).Assembly);

    public EmailMessage Compose(ClaimedOutboundMessage message, string token, TimeSpan remainingValidity)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrEmpty(token);
        var culture = CultureInfo.GetCultureInfo(message.Locale);
        string Text(string key) => Texts.GetString(key, culture) ?? throw new InvalidOperationException($"Missing email text {key}.");

        var link = $"{portalOrigin.GetLeftPart(UriPartial.Authority)}/{message.Locale}/verify-email#token={Uri.EscapeDataString(token)}";
        var validity = remainingValidity.TotalHours switch
        {
            < 1 => Text("ValidityUnderHour"),
            < 2 => Text("ValidityOneHour"),
            var hours => string.Format(culture, Text("ValidityHours"), (int)Math.Floor(hours)),
        };

        var plain = string.Join("\n\n",
            Text("Heading"), Text("Intro"), $"{Text("Action")}:\n{link}", validity, Text("Ignore"), Text("Footer")) + "\n";
        return new EmailMessage(message.RecipientEmail, Text("Subject"), plain, Html(Text, link, validity, message.Locale), message.Id);
    }

    private static string Html(Func<string, string> text, string link, string validity, string locale)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder();
        html.Append(CultureInfo.InvariantCulture, $"<!DOCTYPE html><html lang=\"{E(locale)}\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append(CultureInfo.InvariantCulture, $"<title>{E(text("Subject"))}</title></head>")
            .Append("<body style=\"margin:0;padding:0;background:#f5f7fb;font-family:Inter,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#0f172a;\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"background:#f5f7fb;\"><tr><td align=\"center\" style=\"padding:24px 12px;\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"max-width:560px;background:#ffffff;border-radius:8px;border:1px solid #e2e8f0;\">")
            .Append("<tr><td style=\"padding:32px 28px;\">")
            .Append(CultureInfo.InvariantCulture, $"<h1 style=\"margin:0 0 16px;font-size:22px;line-height:30px;font-weight:600;\">{E(text("Heading"))}</h1>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 24px;font-size:15px;line-height:22px;\">{E(text("Intro"))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 24px;\"><a href=\"{E(link)}\" style=\"display:inline-block;background:#2459D9;color:#ffffff;text-decoration:none;font-weight:600;font-size:15px;line-height:20px;padding:12px 20px;border-radius:8px;\">{E(text("Action"))}</a></p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 8px;font-size:13px;line-height:20px;color:#475569;\">{E(text("LinkFallback"))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 24px;font-size:13px;line-height:20px;word-break:break-all;\"><a href=\"{E(link)}\" style=\"color:#2459D9;\">{E(link)}</a></p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 16px;font-size:14px;line-height:21px;\">{E(validity)}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 24px;font-size:14px;line-height:21px;\">{E(text("Ignore"))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0;font-size:12px;line-height:18px;color:#64748b;\">{E(text("Footer"))}</p>")
            .Append("</td></tr></table></td></tr></table></body></html>");
        return html.ToString();
    }
}
