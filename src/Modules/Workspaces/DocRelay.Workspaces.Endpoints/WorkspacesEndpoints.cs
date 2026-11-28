using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Workspaces.Endpoints;

/// <summary>HTTP routes of the Workspaces module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class WorkspacesEndpoints : IEndpointModule
{
    public string Name => "Workspaces";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
