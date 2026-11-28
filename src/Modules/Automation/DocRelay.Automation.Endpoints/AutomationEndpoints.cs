using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Automation.Endpoints;

/// <summary>HTTP routes of the Automation module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class AutomationEndpoints : IEndpointModule
{
    public string Name => "Automation";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
