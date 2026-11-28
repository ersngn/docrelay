using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Billing.Endpoints;

/// <summary>HTTP routes of the Billing module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class BillingEndpoints : IEndpointModule
{
    public string Name => "Billing";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
