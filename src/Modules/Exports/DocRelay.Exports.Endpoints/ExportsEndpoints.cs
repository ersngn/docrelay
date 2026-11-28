using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Exports.Endpoints;

/// <summary>HTTP routes of the Exports module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class ExportsEndpoints : IEndpointModule
{
    public string Name => "Exports";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
