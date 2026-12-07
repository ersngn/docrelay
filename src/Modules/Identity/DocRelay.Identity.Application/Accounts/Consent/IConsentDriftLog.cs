namespace DocRelay.Identity.Application.Accounts.Consent;

/// <summary>
/// Marks an account completion that was refused because it named a document version other than the published one, or
/// granted marketing consent while none is published (ADR-015 Amendment A5, design §3.5). Repeated events mean that the
/// portal and the API publish different versions, which stops every activation. The event carries the document kind
/// only (<c>terms</c> or <c>marketing</c>): no version, token, address or other request value.
/// </summary>
public interface IConsentDriftLog
{
    void RefusedVersion(string document);
}
