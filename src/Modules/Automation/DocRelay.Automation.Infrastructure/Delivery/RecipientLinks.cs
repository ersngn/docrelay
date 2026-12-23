using System.Net;
using DocRelay.BuildingBlocks.Infrastructure.Email;
using Microsoft.Extensions.Options;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>
/// The one place that builds a recipient link (N01 design §4.8; the form is owner decision OD-N01-6 and is decided again in A02 before any real
/// recipient). The origin comes from the Worker's configuration only, never from a request or a payload.
/// </summary>
internal sealed class RecipientLinks(IOptionsMonitor<InvitationDeliveryOptions> options, DeliveryEnvironment environment)
{
    public bool HasOrigin => Origin() is not null;

    public string For(string locale, string routeToken)
    {
        var origin = Origin() ?? throw new InvalidOperationException("The recipient origin is not configured.");
        return $"{origin.GetLeftPart(UriPartial.Authority)}/{locale}/r/{routeToken}";
    }

    /// <summary>An origin only: no path, query, fragment or credentials. https everywhere; http for a loopback address in Development or Testing.</summary>
    private Uri? Origin()
    {
        if (!Uri.TryCreate(options.CurrentValue.RecipientOrigin, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) + "/" != uri.AbsoluteUri
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        var loopback = IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && loopback && SmtpOptions.IsLocalEnvironment(environment.Name)) ? uri : null;
    }
}
