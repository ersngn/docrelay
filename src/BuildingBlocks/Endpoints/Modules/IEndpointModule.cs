using Microsoft.AspNetCore.Routing;

namespace DocRelay.BuildingBlocks.Endpoints.Modules;

/// <summary>Minimal API route registration for one module, mapped by the API host under <c>/api/v1</c>.</summary>
public interface IEndpointModule
{
    string Name { get; }

    void MapEndpoints(IEndpointRouteBuilder api);
}
