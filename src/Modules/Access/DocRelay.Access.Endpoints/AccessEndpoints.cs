using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Access.Endpoints;

/// <summary>HTTP routes of the Access module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class AccessEndpoints : IEndpointModule
{
    public string Name => "Access";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
