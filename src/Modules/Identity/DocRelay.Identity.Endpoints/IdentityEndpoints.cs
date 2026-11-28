using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Identity.Endpoints;

/// <summary>HTTP routes of the Identity module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class IdentityEndpoints : IEndpointModule
{
    public string Name => "Identity";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
