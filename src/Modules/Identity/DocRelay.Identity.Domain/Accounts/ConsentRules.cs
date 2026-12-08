namespace DocRelay.Identity.Domain.Accounts;

/// <summary>
/// The fixed vocabulary of consent records (ADR-015 Amendment A5): which documents exist, which decisions a record can
/// carry, and the shape of a document version. A version is an opaque label chosen by whoever publishes the document; it
/// carries no meaning here and is compared exactly.
/// </summary>
public static class ConsentRules
{
    public const string TermsDocument = "terms";

    public const string MarketingDocument = "marketing";

    public const string Accepted = "accepted";

    public const string Granted = "granted";

    public const string Withdrawn = "withdrawn";

    public const int VersionMaxLength = 40;

    /// <summary>1 to 40 characters of ASCII letters, digits, dot, underscore and hyphen.</summary>
    public static bool IsVersion(string? value) =>
        value is { Length: > 0 and <= VersionMaxLength } && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
