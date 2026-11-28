using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Audit.Endpoints;

/// <summary>HTTP routes of the Audit module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class AuditEndpoints : IEndpointModule
{
    public string Name => "Audit";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
