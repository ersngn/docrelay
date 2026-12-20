using Microsoft.AspNetCore.Builder;

namespace DocRelay.Identity.Endpoints.Sessions;

/// <summary>
/// Endpoint metadata: this business operation consumes a step-up grant for <see cref="Action"/> (I04 design §5.10, G-12).
/// The architecture gate AR-1 requires it on every mapped operation that the contract flags <c>x-step-up-required: true</c>
/// with <c>x-surface: business</c>; the handler performs the consumption.
/// </summary>
public sealed record StepUpRequirement(string Action);

public static class StepUpRequirementExtensions
{
    public static TBuilder RequireStepUp<TBuilder>(this TBuilder builder, string action)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(action);
        builder.Add(endpoint => endpoint.Metadata.Add(new StepUpRequirement(action)));
        return builder;
    }
}
