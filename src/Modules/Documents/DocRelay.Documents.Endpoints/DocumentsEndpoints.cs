using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Documents.Endpoints;

/// <summary>HTTP routes of the Documents module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class DocumentsEndpoints : IEndpointModule
{
    public string Name => "Documents";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
