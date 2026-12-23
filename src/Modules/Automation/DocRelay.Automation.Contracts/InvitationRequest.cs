namespace DocRelay.Automation.Contracts;

/// <summary>
/// One invitation email, complete: Automation reads no other module, so everything the recipient sees is a snapshot of the caller's data. The
/// text form is redacted; it never shows the address, the business name or the secret.
/// </summary>
/// <param name="CollectionId">The collection the recipient is invited to.</param>
/// <param name="LinkEpoch">The epoch of the link. Every new link has a new one; with the collection it is the business key.</param>
/// <param name="Secret">The link's route token. The caller stores its hash in the same transaction.</param>
/// <param name="LinkExpiresAt">When the link ends; the email is never sent close to it or later.</param>
/// <param name="RecipientEmail">One plain address with a DNS domain.</param>
/// <param name="Locale">The recipient's language, <c>tr</c> or <c>en</c>, whatever the business user's is.</param>
/// <param name="BusinessName">The sender as it calls itself, at most 160 characters. The email shows a neutralized form.</param>
/// <param name="DueAt">When the request is due.</param>
/// <param name="TimeZoneId">The IANA zone in which the due date is shown.</param>
public sealed record InvitationRequest(Guid CollectionId, int LinkEpoch, InvitationSecret Secret, DateTimeOffset LinkExpiresAt, string RecipientEmail, string Locale,
    string BusinessName, DateTimeOffset DueAt, string TimeZoneId)
{
    public override string ToString() => $"{nameof(InvitationRequest)} {{ redacted }}";
}
