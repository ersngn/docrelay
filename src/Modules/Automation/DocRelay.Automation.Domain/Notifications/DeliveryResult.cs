namespace DocRelay.Automation.Domain.Notifications;

/// <summary>A classified delivery result. <see cref="Code"/> is null only for an accepted message.</summary>
public sealed record DeliveryResult
{
    private DeliveryResult(DeliveryResultKind kind, string? code)
    {
        Kind = kind;
        Code = code;
    }

    public static DeliveryResult Accepted { get; } = new(DeliveryResultKind.Accepted, null);

    public static DeliveryResult Unknown { get; } = new(DeliveryResultKind.Unknown, DeliveryCodes.OutcomeUnknown);

    public DeliveryResultKind Kind { get; }

    public string? Code { get; }

    public static DeliveryResult NotAccepted(string code) => new(DeliveryResultKind.NotAccepted, Required(code));

    public static DeliveryResult Refused(string code) => new(DeliveryResultKind.Refused, Required(code));

    private static string Required(string code)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        return code;
    }
}
