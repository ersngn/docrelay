using System.Globalization;
using System.Net;
using System.Resources;
using System.Text;
using DocRelay.Automation.Domain.Invitations;

namespace DocRelay.Automation.Infrastructure.Email;

/// <summary>
/// The invitation email in Turkish or English (N01 design §4.8; owner decision OD-N01-7): who asks, until when, and the personal link. A pure function of
/// its arguments, so a preview can compose it with a placeholder link and without a secret (K01). It shows the business name in its neutralized form
/// (<see cref="ShownBusinessName"/>), says that DocRelay has not verified it, and names no collection, contact or requirement. Every value is
/// HTML-encoded; there is no tracking, remote content or attachment.
/// </summary>
internal static class InvitationEmail
{
    private const string Paragraph = "margin:0 0 16px;font-size:15px;line-height:22px;";
    private const string Small = "margin:0 0 12px;font-size:13px;line-height:20px;color:#475569;";

    private static readonly ResourceManager Texts = new("DocRelay.Automation.Infrastructure.Resources.InvitationEmail", typeof(InvitationEmail).Assembly);

    /// <param name="locale">The recipient's language, <c>tr</c> or <c>en</c>.</param>
    /// <param name="businessName">The sender's name as entered.</param>
    /// <param name="dueAt">The due instant.</param>
    /// <param name="timeZoneId">The IANA zone in which it is shown, named beside it.</param>
    /// <param name="link">The recipient link.</param>
    public static InvitationEmailText Compose(string locale, string businessName, DateTimeOffset dueAt, string timeZoneId, string link)
    {
        var culture = CultureInfo.GetCultureInfo(locale);
        string Text(string key) => Texts.GetString(key, culture) ?? throw new InvalidOperationException($"Missing email text {key}.");

        var business = ShownBusinessName.From(businessName) ?? Text("UnnamedBusiness");
        var due = string.Format(culture, Text("Due"), LocalTime(dueAt, timeZoneId, culture), timeZoneId);
        var subject = string.Format(culture, Text("Subject"), business);
        var plain = string.Join("\n\n",
            string.Format(culture, Text("Intro"), business), due, $"{Text("Action")}:\n{link}", Text("Personal"), Text("Unverified"), Text("Unexpected")) + "\n";
        return new InvitationEmailText(subject, plain, Html(Text, culture, subject, business, due, link));
    }

    private static string LocalTime(DateTimeOffset instant, string timeZoneId, CultureInfo culture) =>
        TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId)).ToString("d MMMM yyyy HH':'mm", culture);

    private static string Html(Func<string, string> text, CultureInfo culture, string subject, string business, string due, string link)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        // The name keeps its own direction: a right-to-left name must not reorder the sentence around it.
        var intro = string.Format(culture, E(text("Intro")), $"<strong><bdi>{E(business)}</bdi></strong>");
        var html = new StringBuilder();
        html.Append(CultureInfo.InvariantCulture, $"<!DOCTYPE html><html lang=\"{E(culture.Name)}\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append(CultureInfo.InvariantCulture, $"<title>{E(subject)}</title></head>")
            .Append("<body style=\"margin:0;padding:0;background:#f5f7fb;font-family:Inter,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#0f172a;\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"background:#f5f7fb;\"><tr><td align=\"center\" style=\"padding:24px 12px;\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"max-width:560px;background:#ffffff;border-radius:8px;border:1px solid #e2e8f0;\">")
            .Append("<tr><td style=\"padding:32px 28px;\">")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"{Paragraph}\">{intro}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"{Paragraph}\">{E(due)}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 24px;\"><a href=\"{E(link)}\" style=\"display:inline-block;background:#2459D9;color:#ffffff;text-decoration:none;font-weight:600;font-size:15px;line-height:20px;padding:12px 20px;border-radius:8px;\">{E(text("Action"))}</a></p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"margin:0 0 24px;font-size:13px;line-height:20px;word-break:break-all;\"><a href=\"{E(link)}\" style=\"color:#2459D9;\">{E(link)}</a></p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"{Small}\">{E(text("Personal"))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"{Small}\">{E(text("Unverified"))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p style=\"{Small}\">{E(text("Unexpected"))}</p>")
            .Append("</td></tr></table></td></tr></table></body></html>");
        return html.ToString();
    }
}
