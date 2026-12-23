using System.Globalization;
using System.Text.RegularExpressions;
using DocRelay.Automation.Infrastructure.Email;

namespace DocRelay.UnitTests.Automation;

/// <summary>The invitation email (N01 design §4.8, INV-9; matrix T25, S5): exact text in both languages, the due date in the requested zone, and nothing but the real link.</summary>
public sealed partial class InvitationEmailTests
{
    private const string Link = "https://portal.example.test/en/r/Ab-_0123456789abcdefghijklmnopqrstuvwxyzABCD";

    /// <summary>15 January 2027, 17:00 in Istanbul.</summary>
    private static readonly DateTimeOffset Due = new(2027, 1, 15, 14, 0, 0, TimeSpan.Zero);

    private static InvitationEmailText Compose(string locale = "en", string business = "Acme", DateTimeOffset? due = null, string zone = "Europe/Istanbul") =>
        InvitationEmail.Compose(locale, business, due ?? Due, zone, Link);

    [Fact]
    public void The_english_text_is_the_approved_one()
    {
        var email = Compose();

        Assert.Equal("Acme has requested documents from you", email.Subject);
        Assert.Equal($"""
            Acme has asked you to provide documents or information through DocRelay.

            Due date: 15 January 2027 17:00 (Europe/Istanbul)

            Open the request:
            {Link}

            This link is personal. Please do not forward this email.

            The sender entered this business name. DocRelay has not verified it.

            If you did not expect this request, you can ignore this email.

            """, email.TextBody, ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void The_turkish_text_is_the_approved_one()
    {
        var email = Compose("tr", "Örnek Muhasebe");

        Assert.Equal("Örnek Muhasebe sizden belge talep ediyor", email.Subject);
        Assert.Equal($"""
            Örnek Muhasebe, DocRelay üzerinden sizden belge veya bilgi istiyor.

            Son tarih: 15 Ocak 2027 17:00 (Europe/Istanbul)

            Talebi aç:
            {Link}

            Bu bağlantı size özeldir. Lütfen bu e-postayı başkasına iletmeyin.

            Bu işletme adını gönderen girmiştir. DocRelay bu adı doğrulamamıştır.

            Bu talebi beklemiyorsanız bu e-postayı dikkate almayabilirsiniz.

            """, email.TextBody, ignoreLineEndingDifferences: true);
    }

    /// <summary>INV-9: the instant is shown in the zone of the request, across midnight, daylight saving gaps and overlaps, whatever the server's zone is.</summary>
    [Theory]
    [InlineData("2027-01-14T21:00:00Z", "Europe/Istanbul", "15 January 2027 00:00")]   // midnight: already the next day there
    [InlineData("2027-01-15T04:59:00Z", "America/New_York", "14 January 2027 23:59")]  // still the day before there
    [InlineData("2026-03-29T00:59:00Z", "Europe/Berlin", "29 March 2026 01:59")]       // the last minute before the clocks go forward
    [InlineData("2026-03-29T01:00:00Z", "Europe/Berlin", "29 March 2026 03:00")]       // 02:00 to 03:00 does not exist
    [InlineData("2026-10-25T00:30:00Z", "Europe/Berlin", "25 October 2026 02:30")]     // the first 02:30, in summer time
    [InlineData("2026-10-25T01:30:00Z", "Europe/Berlin", "25 October 2026 02:30")]     // the second one
    [InlineData("2026-07-01T12:00:00+05:00", "Etc/UTC", "1 July 2026 07:00")]           // the offset of the value does not matter
    [InlineData("2026-07-01T12:00:00Z", "Asia/Kathmandu", "1 July 2026 17:45")]
    public void The_due_date_is_local_to_the_requested_zone(string due, string zone, string expected) =>
        Assert.Contains($"Due date: {expected} ({zone})", Compose(due: DateTimeOffset.Parse(due, CultureInfo.InvariantCulture), zone: zone).TextBody, StringComparison.Ordinal);

    /// <summary>The recipient's language decides, never the server's culture.</summary>
    [Theory]
    [InlineData("ar-SA")] // another calendar and other digits
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public async Task The_server_culture_changes_nothing(string culture)
    {
        var (english, turkish) = (Compose(), Compose("tr"));
        await Task.Run(() => // a flow of its own: the culture does not leak into other tests
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(english, Compose());
            Assert.Equal(turkish, Compose("tr"));
        }, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("tr")]
    public void The_html_says_the_same_and_holds_no_link_but_the_real_one(string locale)
    {
        var email = Compose(locale, "Evil https://evil.example/x <a href='https://evil.example'>Acme</a> & Co");

        Assert.Equal([Link, Link], Href().Matches(email.HtmlBody).Select(static m => m.Groups[1].Value));
        Assert.Equal(1, Url().Count(email.TextBody));
        Assert.Contains($"lang=\"{locale}\"", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("<bdi>Evil https evil. example x &lt;a href=&#39;https evil. example&#39;&gt;Acme&lt; a&gt; &amp; Co</bdi>", email.HtmlBody, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "<img", "<script", "<style", "src=", "url(", "utm_", "track" })
        {
            Assert.DoesNotContain(forbidden, email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        }

        // Every sentence of the plain text stands in the HTML too, encoded.
        foreach (var line in email.TextBody.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Where(static l => !l.EndsWith(':')))
        {
            Assert.Contains(System.Net.WebUtility.HtmlEncode(line), email.HtmlBody, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("en", "An organization has requested documents from you")]
    [InlineData("tr", "Bir kuruluş sizden belge talep ediyor")]
    public void A_name_that_cannot_be_shown_is_replaced(string locale, string subject) => Assert.Equal(subject, Compose(locale, "://").Subject);

    [Fact]
    public void The_subject_is_one_line_and_a_format_item_in_a_name_is_only_text()
    {
        var email = Compose(business: "Acme\r\nBcc: victim {0} {1}");

        Assert.DoesNotContain('\n', email.Subject);
        Assert.DoesNotContain('\r', email.Subject);
        Assert.Equal("AcmeBcc victim {0} {1} has requested documents from you", email.Subject);
        Assert.Equal("InvitationEmailText { redacted }", email.ToString());
    }

    [Fact]
    public void Both_languages_hold_the_same_texts()
    {
        var texts = new System.Resources.ResourceManager("DocRelay.Automation.Infrastructure.Resources.InvitationEmail", typeof(InvitationEmail).Assembly);
        string[] Keys(string culture) => texts.GetResourceSet(CultureInfo.GetCultureInfo(culture), createIfNotExists: true, tryParents: false)!
            .Cast<System.Collections.DictionaryEntry>().Select(static e => (string)e.Key).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["Action", "Due", "Intro", "Personal", "Subject", "Unexpected", "UnnamedBusiness", "Unverified"], Keys("tr"));
        Assert.Equal(Keys("tr"), Keys("")); // the neutral texts are the English ones
    }

    [GeneratedRegex("href=\"([^\"]*)\"")]
    private static partial Regex Href();

    [GeneratedRegex("https?://")]
    private static partial Regex Url();
}
