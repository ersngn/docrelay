using DocRelay.BuildingBlocks.Infrastructure.Modules;
using Microsoft.AspNetCore.Routing;

namespace DocRelay.Contacts.Endpoints;

/// <summary>HTTP routes of the Contacts module under /api/v1. No routes are exposed until a story defines them.</summary>
public sealed class ContactsEndpoints : IEndpointModule
{
    public string Name => "Contacts";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
    }
}
