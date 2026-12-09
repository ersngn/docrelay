using DocRelay.BuildingBlocks.Application.Security;

namespace DocRelay.Workspaces.Application;

internal static class WorkspaceActor
{
    /// <summary>The verified business user id of the request, or null for any other caller (never request data).</summary>
    public static Guid? BusinessUserId(ICurrentActor actor) =>
        actor is { IsAuthenticated: true, Audience: ActorAudience.Business } && Guid.TryParse(actor.SubjectId, out var id) && id != Guid.Empty
            ? id
            : null;
}
