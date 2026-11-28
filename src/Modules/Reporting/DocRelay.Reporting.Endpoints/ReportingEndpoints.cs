using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Reporting.Endpoints;

/// <summary>HTTP routes of the Reporting module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class ReportingEndpoints : IEndpointModule
{
    public string Name => "Reporting";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
