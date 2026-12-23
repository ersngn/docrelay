namespace DocRelay.Automation.Infrastructure.Email;

/// <summary>A composed invitation in both forms. Never printed: it holds the link and the business name.</summary>
internal sealed record InvitationEmailText(string Subject, string TextBody, string HtmlBody)
{
    public override string ToString() => $"{nameof(InvitationEmailText)} {{ redacted }}";
}
