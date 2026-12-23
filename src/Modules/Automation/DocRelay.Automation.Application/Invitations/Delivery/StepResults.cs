using DocRelay.Automation.Domain.Notifications;
using DocRelay.BuildingBlocks.Application.Jobs;

namespace DocRelay.Automation.Application.Invitations.Delivery;

/// <summary>The delivery rules' results in the terms of the job runtime, and back.</summary>
internal static class StepResults
{
    public static DeliveryResult ToDelivery(ExternalStepResult result) => result.Kind switch
    {
        ExternalStepResultKind.Accepted => DeliveryResult.Accepted,
        ExternalStepResultKind.NotAccepted => DeliveryResult.NotAccepted(result.Code),
        ExternalStepResultKind.Refused => DeliveryResult.Refused(result.Code),
        _ => DeliveryResult.Unknown,
    };

    public static ExternalStepResult From(DeliveryResult result) => result.Kind switch
    {
        DeliveryResultKind.Accepted => ExternalStepResult.Accepted,
        DeliveryResultKind.NotAccepted => ExternalStepResult.NotAccepted(result.Code!), // null only for an accepted message
        DeliveryResultKind.Refused => ExternalStepResult.Refused(result.Code!, JobCode(result.Code!)),
        _ => ExternalStepResult.Unknown,
    };

    /// <summary>A job row carries only the runtime's codes; the precise one is on the notification and the attempt.</summary>
    private static string JobCode(string code) => code switch
    {
        DeliveryCodes.Expired => JobErrorCodes.Expired,
        DeliveryCodes.PayloadInvalid => JobErrorCodes.PayloadInvalid,
        _ => JobErrorCodes.ProviderRefused,
    };
}
