namespace DocRelay.Automation.Contracts;

/// <summary>
/// The complete, encoded route token of a recipient link, as the module that issued it hands it over once (N01 design §4.2). Automation
/// encrypts it until the email is sent; it never creates, hashes or checks one. The value is readable by Automation only and is never part of
/// a text form.
/// </summary>
public sealed class InvitationSecret
{
    /// <summary>43 URL-safe characters carry the 256 bits that SAD §07 requires.</summary>
    public const int MinLength = 43;

    public const int MaxLength = 512;

    /// <param name="routeToken">43 to 512 characters <c>A-Z a-z 0-9 _ -</c>.</param>
    public InvitationSecret(string routeToken)
    {
        ArgumentNullException.ThrowIfNull(routeToken);
        var valid = routeToken.Length is >= MinLength and <= MaxLength;
        foreach (var c in routeToken) // no lambda or static helper: a Contracts type has no static state or delegate (ADR-019 §2.4)
        {
            valid = valid && (char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        }

        Value = valid ? routeToken : throw new ArgumentException("A route token has 43 to 512 characters A-Z, a-z, 0-9, _ and -.", nameof(routeToken));
    }

    internal string Value { get; }

    public override string ToString() => $"{nameof(InvitationSecret)} {{ redacted }}";
}
