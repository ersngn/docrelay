namespace DocRelay.Automation.Infrastructure.Delivery;

/// <summary>The host's environment name; an unknown or empty one is never a development environment.</summary>
internal sealed record DeliveryEnvironment(string Name);
