using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Templates.Endpoints;

/// <summary>HTTP routes of the Templates module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class TemplatesEndpoints : IEndpointModule
{
    public string Name => "Templates";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
