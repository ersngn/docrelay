using System.Text;
using DocRelay.Automation.Contracts;
using DocRelay.Automation.Domain.Invitations;

namespace DocRelay.Automation.Application.Invitations.Queueing;

/// <summary>Refuses a request that could never be sent. The message names the field and never its value (N01 design §4.2).</summary>
internal static class InvitationRequestCheck
{
    public static void Require(InvitationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Require(request.CollectionId != Guid.Empty, nameof(request.CollectionId));
        Require(request.LinkEpoch >= 0, nameof(request.LinkEpoch));
        Require(request.Secret is not null, nameof(request.Secret));
        Require(InvitationRules.IsSendableAddress(request.RecipientEmail), nameof(request.RecipientEmail));
        Require(InvitationRules.IsLocale(request.Locale), nameof(request.Locale));
        Require(IsBusinessName(request.BusinessName), nameof(request.BusinessName));
        Require(IsTimeZone(request.TimeZoneId), nameof(request.TimeZoneId));
    }

    public static void Require(bool valid, string field)
    {
        if (!valid)
        {
            throw new ArgumentException($"The invitation's {field} is not valid.", field);
        }
    }

    private static bool IsBusinessName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.EnumerateRunes().Count() <= InvitationRules.BusinessNameMaxCodePoints;

    /// <summary>An IANA id in its exact spelling: the email shows it. Its form comes first, because the platform looks an id up as a file path.</summary>
    private static bool IsTimeZone(string? value) =>
        value is not null && value.Split('/').All(static part => part.Length > 0 && part.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '+'))
        && TimeZoneInfo.TryFindSystemTimeZoneById(value, out var zone) && zone.HasIanaId && zone.Id == value;
}
