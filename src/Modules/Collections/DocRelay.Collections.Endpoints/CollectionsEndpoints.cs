using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Collections.Endpoints;

/// <summary>HTTP routes of the Collections module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class CollectionsEndpoints : IEndpointModule
{
    public string Name => "Collections";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
