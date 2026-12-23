using DocRelay.Automation.Application.Invitations;
using DocRelay.Automation.Application.Invitations.Delivery;
using DocRelay.Automation.Infrastructure.Email;
using DocRelay.BuildingBlocks.Application.Jobs;
using DocRelay.BuildingBlocks.Infrastructure.Email;

namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>Composes the email of a send job. The job id is the message's stable id, so every attempt carries the same Message-ID.</summary>
internal sealed class InvitationEmailComposer(RecipientLinks links) : IInvitationEmailComposer
{
    public ExternalStepInput Compose(InvitationContent content, Guid jobId)
    {
        ArgumentNullException.ThrowIfNull(content);
        var email = InvitationEmail.Compose(content.Locale, content.BusinessName, content.DueAt, content.TimeZoneId, links.For(content.Locale, content.LinkSecret));
        return new InvitationEmailInput(new EmailMessage(content.RecipientEmail, email.Subject, email.TextBody, email.HtmlBody, jobId));
    }
}
