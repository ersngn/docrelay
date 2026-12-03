using Microsoft.AspNetCore.Identity;

namespace DocRelay.Identity.Infrastructure.Accounts;

/// <summary>
/// The global ASP.NET Core Identity account (<c>identity.users</c>, Database Design §08). Not a tenant entity: no
/// workspace id, no membership, no tenant role.
/// </summary>
public sealed class DocRelayUser : IdentityUser<Guid>
{
    /// <summary>Null while the account is pending; set by the mailbox owner at activation.</summary>
    public string? DisplayName { get; set; }

    public string Locale { get; set; } = "";

    public string TimeZone { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Never the email address (the framework default would print the user name).</summary>
    public override string ToString() => $"{nameof(DocRelayUser)} {{ redacted }}";
}
